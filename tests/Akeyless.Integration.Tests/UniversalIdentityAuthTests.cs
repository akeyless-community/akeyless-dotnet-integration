using System.Text.Json;
using akeyless.Client;
using Akeyless.IIS.Agent;
using Akeyless.IIS.Agent.Services.Authentication;
using Akeyless.Integration.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Akeyless.Integration.Tests;

public sealed class UniversalIdentityAuthTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("akl-uid").FullName;

    private string TokenFile => Path.Combine(_dir, "state", "uid-token");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Rotation_persists_the_new_token_across_restarts()
    {
        await using var gateway = await StubGateway.StartAsync();
        var server = new UidServer(gateway, "u-seed");
        var (tokens, api) = Create(gateway, "u-seed");

        Assert.NotNull(tokens.Authenticate(api.Client)?.Token);
        tokens.Rotate(api.Client);
        tokens.Rotate(api.Client);
        Assert.Equal("u-rotated-2", server.Current);

        // A restart still has the original seed in its configuration.
        var (restarted, api2) = Create(gateway, "u-seed");
        Assert.NotNull(restarted.Authenticate(api2.Client)?.Token);
    }

    [Fact]
    public async Task Token_is_saved_before_it_is_acknowledged()
    {
        await using var gateway = await StubGateway.StartAsync();
        var server = new UidServer(gateway, "u-seed");
        UidTokenState? onDiskAtAck = null;
        server.OnAck = () => onDiskAtAck = new UidTokenStore(TokenFile).Read();
        var (tokens, api) = Create(gateway, "u-seed");

        tokens.Rotate(api.Client);

        Assert.Equal("u-seed", onDiskAtAck?.Current);
        Assert.Equal("u-rotated-1", onDiskAtAck?.Pending);
    }

    [Theory]
    [InlineData(true)] // the acknowledgement was applied, only the reply was lost
    [InlineData(false)] // the acknowledgement never arrived
    public async Task Interrupted_acknowledgement_is_recovered_after_a_restart(bool applied)
    {
        await using var gateway = await StubGateway.StartAsync();
        var server = new UidServer(gateway, "u-seed") { FailNextAck = true, ApplyFailedAck = applied };
        var (tokens, api) = Create(gateway, "u-seed");
        Assert.Throws<ApiException>(() => tokens.Rotate(api.Client));

        var (restarted, api2) = Create(gateway, "u-seed");
        Assert.NotNull(restarted.Authenticate(api2.Client)?.Token);

        Assert.Equal("u-rotated-1", server.Current);
        var state = new UidTokenStore(TokenFile).Read();
        Assert.Equal("u-rotated-1", state?.Current);
        Assert.Null(state?.Pending);
    }

    [Fact]
    public async Task Unwritable_token_file_never_acknowledges_a_rotation()
    {
        await using var gateway = await StubGateway.StartAsync();
        var server = new UidServer(gateway, "u-seed");
        var (tokens, api) = Create(gateway, "u-seed");
        tokens.Authenticate(api.Client);

        // A directory in place of the temporary file makes the next write fail on every OS.
        Directory.CreateDirectory(TokenFile + ".tmp");
        Assert.Throws<AgentAuthConfigurationException>(() => tokens.Rotate(api.Client));

        Assert.Equal("u-seed", server.Current);
        Assert.NotNull(tokens.Authenticate(api.Client)?.Token);
    }

    [Fact]
    public async Task New_seed_in_configuration_replaces_the_stored_token()
    {
        await using var gateway = await StubGateway.StartAsync();
        var server = new UidServer(gateway, "u-seed");
        var (tokens, api) = Create(gateway, "u-seed");
        tokens.Rotate(api.Client);

        server.Current = "u-new-seed";
        var (restarted, api2) = Create(gateway, "u-new-seed");
        Assert.NotNull(restarted.Authenticate(api2.Client)?.Token);
    }

    [Fact]
    public async Task Without_rotation_the_file_is_reread_and_left_alone()
    {
        await using var gateway = await StubGateway.StartAsync();
        var server = new UidServer(gateway, "u-one");
        Directory.CreateDirectory(Path.GetDirectoryName(TokenFile)!);
        File.WriteAllText(TokenFile, "u-one\n");
        var (tokens, api) = Create(gateway, seed: "", rotationMinutes: 0);
        Assert.NotNull(tokens.Authenticate(api.Client)?.Token);

        server.Current = "u-two";
        File.WriteAllText(TokenFile, "u-two\n");
        Assert.NotNull(tokens.Authenticate(api.Client)?.Token);
        Assert.Equal("u-two\n", File.ReadAllText(TokenFile));
        Assert.DoesNotContain(gateway.Requests, r => r.Path == "/uid-rotate-token");
    }

    [Fact]
    public void Token_file_is_protected()
    {
        new UidTokenStore(TokenFile).Write(new UidTokenState("u-seed"));
        if (OperatingSystem.IsWindows())
        {
            Assert.DoesNotContain("u-seed", File.ReadAllText(TokenFile));
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(TokenFile));
        }

        Assert.Equal("u-seed", new UidTokenStore(TokenFile).Read()?.Current);
    }

    [Fact]
    public async Task Rotation_service_rotates_at_startup()
    {
        await using var gateway = await StubGateway.StartAsync();
        var server = new UidServer(gateway, "u-seed");
        var options = CreateOptions(gateway, "u-seed", 15);
        var api = new GatewayApi(options);
        using var service = new UniversalIdentityRotationService(
            options,
            api,
            new UniversalIdentityTokenManager(options, NullLogger<UniversalIdentityTokenManager>.Instance),
            NullLogger<UniversalIdentityRotationService>.Instance);

        await service.StartAsync(default);
        for (var i = 0; i < 100 && server.Current != "u-rotated-1"; i++)
        {
            await Task.Delay(50);
        }

        await service.StopAsync(default);
        Assert.Equal("u-rotated-1", server.Current);
    }

    private (UniversalIdentityTokenManager Tokens, GatewayApi Api) Create(
        StubGateway gateway, string seed, int rotationMinutes = 15)
    {
        var options = CreateOptions(gateway, seed, rotationMinutes);
        return (
            new UniversalIdentityTokenManager(options, NullLogger<UniversalIdentityTokenManager>.Instance),
            new GatewayApi(options));
    }

    private IOptions<AgentOptions> CreateOptions(StubGateway gateway, string seed, int rotationMinutes) =>
        Options.Create(new AgentOptions
        {
            GatewayUrl = gateway.Url,
            AccessType = "universal_identity",
            UidToken = seed,
            UidTokenFile = TokenFile,
            UidRotationMinutes = rotationMinutes,
        });

    /// <summary>Mirrors the auth service: only the current token authenticates, and an ack swaps in the new one.</summary>
    private sealed class UidServer
    {
        private int _count;
        private string? _rotated;

        public UidServer(StubGateway gateway, string current)
        {
            Current = current;
            gateway.Handler = Handle;
        }

        public string Current { get; set; }

        public bool FailNextAck { get; set; }

        public bool ApplyFailedAck { get; set; }

        public Action? OnAck { get; set; }

        private (int, object) Handle(string path, JsonElement body)
        {
            if (StubGateway.Field(body, "uid-token") != Current)
            {
                return (401, new { error = "Invalid Token" });
            }

            if (path == "/auth")
            {
                return StubGateway.Field(body, "access-type") == "universal_identity"
                    ? (200, new { token = "t-uid" })
                    : (400, new { error = "wrong access type" });
            }

            if (StubGateway.Field(body, "send-manual-ack-token") is not { Length: > 0 } ack)
            {
                Assert.True(body.GetProperty("with-manual-ack").GetBoolean());
                _rotated = "u-rotated-" + ++_count;
                return (200, new { token = _rotated });
            }

            OnAck?.Invoke();
            if (ack != _rotated)
            {
                return (404, new { error = "Failed to get token" });
            }

            var fail = FailNextAck;
            FailNextAck = false;
            if (!fail || ApplyFailedAck)
            {
                Current = ack;
            }

            return fail ? (503, new { error = "unavailable" }) : (200, new { token = ack });
        }
    }
}
