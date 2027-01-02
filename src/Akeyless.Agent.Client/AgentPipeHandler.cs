using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Akeyless.Agent.Client;

/// <summary>
/// Sends HTTP requests over the agent's named pipe, which tells the agent which Windows account is calling.
/// Written by hand because HttpClient on .NET Framework cannot use a custom transport. One connection per request.
/// </summary>
internal sealed class AgentPipeHandler : HttpMessageHandler
{
    private const int ConnectTimeoutMs = 10_000;
    private const int MaxHeaderBytes = 32 * 1024;
    private readonly Func<CancellationToken, Task<Stream>> _connect;

    public AgentPipeHandler(string pipeName, string? ownerSid)
        : this(ct => ConnectAsync(pipeName, ownerSid, ct))
    {
    }

    internal AgentPipeHandler(Func<CancellationToken, Task<Stream>> connect) => _connect = connect;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null
            ? Array.Empty<byte>()
            : await request.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        var head = new StringBuilder()
            .Append(request.Method).Append(' ').Append(request.RequestUri!.PathAndQuery).Append(" HTTP/1.1\r\n")
            .Append("Host: localhost\r\nAccept: application/json\r\n")
            .Append("Content-Length: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        if (request.Content?.Headers.ContentType is { } type)
        {
            head.Append("Content-Type: ").Append(type).Append("\r\n");
        }

        var headBytes = Encoding.ASCII.GetBytes(head.Append("\r\n").ToString());
        var message = new byte[headBytes.Length + body.Length];
        headBytes.CopyTo(message, 0);
        body.CopyTo(message, headBytes.Length);

        using var stream = await _connect(cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(message, 0, message.Length, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        return await new ResponseReader(stream, cancellationToken).ReadAsync(request).ConfigureAwait(false);
    }

    private static async Task<Stream> ConnectAsync(string pipeName, string? ownerSid, CancellationToken cancellationToken)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            throw new PlatformNotSupportedException("The agent's named pipe is available on Windows only.");
        }

        // Identification lets the agent see who is calling, without being able to act as the caller.
        var pipe = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync(ConnectTimeoutMs, cancellationToken).ConfigureAwait(false);
            PipeOwner.Verify(pipe, ownerSid);
            return pipe;
        }
        catch (TimeoutException ex)
        {
            pipe.Dispose();
            throw new HttpRequestException(
                "The Akeyless agent is not listening on pipe '" + pipeName + "'. Check that the service is running.", ex);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    private sealed class ResponseReader
    {
        private readonly Stream _stream;
        private readonly CancellationToken _ct;
        private readonly byte[] _buffer = new byte[8192];
        private int _position;
        private int _length;

        public ResponseReader(Stream stream, CancellationToken ct)
        {
            _stream = stream;
            _ct = ct;
        }

        public async Task<HttpResponseMessage> ReadAsync(HttpRequestMessage request)
        {
            var status = (await ReadLineAsync().ConfigureAwait(false)).Split(' ');
            if (status.Length < 2 || !int.TryParse(status[1], NumberStyles.None, CultureInfo.InvariantCulture, out var code))
            {
                throw new HttpRequestException("The agent returned an invalid response.");
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var line = await ReadLineAsync().ConfigureAwait(false);
                 line.Length > 0;
                 line = await ReadLineAsync().ConfigureAwait(false))
            {
                var colon = line.IndexOf(':');
                if (colon > 0)
                {
                    headers[line.Substring(0, colon)] = line.Substring(colon + 1).Trim();
                }
            }

            var body = new MemoryStream();
            if (headers.TryGetValue("Transfer-Encoding", out var encoding) &&
                encoding.Equals("chunked", StringComparison.OrdinalIgnoreCase))
            {
                while (true)
                {
                    var size = ParseLength((await ReadLineAsync().ConfigureAwait(false)).Split(';')[0], NumberStyles.AllowHexSpecifier);
                    if (size == 0)
                    {
                        break;
                    }

                    await CopyAsync(body, size).ConfigureAwait(false);
                    await ReadLineAsync().ConfigureAwait(false);
                }
            }
            else if (headers.TryGetValue("Content-Length", out var length))
            {
                await CopyAsync(body, ParseLength(length, NumberStyles.None)).ConfigureAwait(false);
            }

            return new HttpResponseMessage((HttpStatusCode)code)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(body.ToArray()),
            };
        }

        private static int ParseLength(string value, NumberStyles style) =>
            int.TryParse(value.Trim(), style, CultureInfo.InvariantCulture, out var n) && n >= 0
                ? n
                : throw new HttpRequestException("The agent returned an invalid response.");

        private async Task<string> ReadLineAsync()
        {
            var line = new StringBuilder();
            while (true)
            {
                var b = await ReadByteAsync().ConfigureAwait(false);
                if (b == (byte)'\n')
                {
                    return line.ToString().TrimEnd('\r');
                }

                if (line.Length >= MaxHeaderBytes)
                {
                    throw new HttpRequestException("The agent returned an invalid response.");
                }

                line.Append((char)b);
            }
        }

        private async Task CopyAsync(Stream target, int count)
        {
            while (count > 0)
            {
                if (_position == _length)
                {
                    await FillAsync().ConfigureAwait(false);
                }

                var n = Math.Min(count, _length - _position);
                target.Write(_buffer, _position, n);
                _position += n;
                count -= n;
            }
        }

        private async Task<byte> ReadByteAsync()
        {
            if (_position == _length)
            {
                await FillAsync().ConfigureAwait(false);
            }

            return _buffer[_position++];
        }

        private async Task FillAsync()
        {
            _position = 0;
            _length = await _stream.ReadAsync(_buffer, 0, _buffer.Length, _ct).ConfigureAwait(false);
            if (_length == 0)
            {
                throw new HttpRequestException("The agent closed the connection before the response was complete.");
            }
        }
    }

    /// <summary>
    /// Any local user can create a pipe with the agent's name while the agent is stopped, and answer with values of
    /// their choice. Only SYSTEM, Administrators and service accounts are trusted, unless another owner is configured.
    /// </summary>
    private static class PipeOwner
    {
        private const int KernelObject = 6;
        private const int OwnerInformation = 1;

        public static void Verify(NamedPipeClientStream pipe, string? expectedSid)
        {
            var owner = Read(pipe);
            var trusted = expectedSid != null
                ? owner.Equals(expectedSid, StringComparison.OrdinalIgnoreCase)
                : owner == "S-1-5-18" || owner == "S-1-5-32-544" || owner.StartsWith("S-1-5-80-", StringComparison.Ordinal);
            if (!trusted)
            {
                throw new HttpRequestException(
                    "The pipe is owned by " + owner + ", which is not trusted to run the Akeyless agent. If that is the " +
                    "agent's service account, use pipe://<name>?owner=" + owner + ".");
            }
        }

        private static string Read(NamedPipeClientStream pipe)
        {
            var error = GetSecurityInfo(
                pipe.SafePipeHandle, KernelObject, OwnerInformation, out var owner, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var descriptor);
            if (error != 0)
            {
                throw new HttpRequestException("The owner of the agent's pipe could not be read.", new Win32Exception(error));
            }

            try
            {
                if (!ConvertSidToStringSid(owner, out var text))
                {
                    throw new HttpRequestException("The owner of the agent's pipe could not be read.");
                }

                try
                {
                    return Marshal.PtrToStringUni(text)!;
                }
                finally
                {
                    LocalFree(text);
                }
            }
            finally
            {
                LocalFree(descriptor);
            }
        }

        [DllImport("advapi32.dll")]
        private static extern int GetSecurityInfo(
            SafeHandle handle, int objectType, int information, out IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr descriptor);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "ConvertSidToStringSidW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ConvertSidToStringSid(IntPtr sid, out IntPtr text);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);
    }
}
