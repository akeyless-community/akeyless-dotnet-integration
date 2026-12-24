using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace Akeyless.Bootstrap.Tests
{
    /// <summary>Loopback stand-in for the IIS agent; returns the current values for every resolve call.</summary>
    internal sealed class StubAgent : IDisposable
    {
        private readonly HttpListener _listener = new HttpListener();

        public StubAgent()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Url = "http://127.0.0.1:" + ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            _listener.Prefixes.Add(Url + "/");
            _listener.Start();
            Task.Run(Serve);
        }

        public string Url { get; }

        public void SetVersion(string version) =>
            Values = new Dictionary<string, string>
            {
                ["/test/api-key"] = "api-key-" + version,
                ["/test/sql"] = "Server=sql;Password=" + version,
            };

        private volatile Dictionary<string, string> Values;

        public void Dispose() => _listener.Close();

        private async Task Serve()
        {
            try
            {
                while (true)
                {
                    var context = await _listener.GetContextAsync().ConfigureAwait(false);
                    var json = "{\"pathToValue\":{" +
                        string.Join(",", Values.Select(v => "\"" + v.Key + "\":\"" + v.Value + "\"")) + "}}";
                    var bytes = Encoding.UTF8.GetBytes(json);
                    context.Response.ContentType = "application/json";
                    context.Response.OutputStream.Write(bytes, 0, bytes.Length);
                    context.Response.Close();
                }
            }
            catch (Exception ex) when (ex is HttpListenerException || ex is ObjectDisposedException)
            {
                // Listener closed at the end of the test.
            }
        }
    }
}
