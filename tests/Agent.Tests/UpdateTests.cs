using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using SageConnected.Agent.Config;
using SageConnected.Agent.Update;

namespace SageConnected.Agent.Tests;

public class UpdateVerifierTests
{
    private const string Sha = "3f79bb7b435b05321651daefd374cdc681dc06faa65e374e38337b88ca046dea";

    [Fact]
    public void Valid_signature_is_accepted()
    {
        (string publicKey, Func<byte[], string> sign) = NewKey();
        var manifest = new UpdateManifest("1.2.0", "https://example.com/a.exe", Sha, sign(UpdateVerifier.SignedMessage("1.2.0", Sha)));

        Assert.True(UpdateVerifier.VerifySignature(manifest, publicKey));
        // El hash se firma en minúsculas: un manifiesto con mayúsculas sigue siendo válido.
        Assert.True(UpdateVerifier.VerifySignature(manifest with { Sha256 = Sha.ToUpperInvariant() }, publicKey));
    }

    [Fact]
    public void Tampered_manifest_or_wrong_key_is_rejected()
    {
        (string publicKey, Func<byte[], string> sign) = NewKey();
        (string otherKey, _) = NewKey();
        var manifest = new UpdateManifest("1.2.0", "https://example.com/a.exe", Sha, sign(UpdateVerifier.SignedMessage("1.2.0", Sha)));

        Assert.False(UpdateVerifier.VerifySignature(manifest with { Version = "1.3.0" }, publicKey));
        Assert.False(UpdateVerifier.VerifySignature(manifest with { Sha256 = new string('0', 64) }, publicKey));
        Assert.False(UpdateVerifier.VerifySignature(manifest, otherKey));
        Assert.False(UpdateVerifier.VerifySignature(manifest with { Signature = "no-es-base64!" }, publicKey));
        Assert.False(UpdateVerifier.VerifySignature(manifest with { Signature = Convert.ToBase64String(new byte[10]) }, publicKey));
        Assert.False(UpdateVerifier.VerifySignature(manifest, Convert.ToBase64String(new byte[5])));
    }

    [Fact]
    public void Signed_message_format_is_stable()
    {
        Assert.Equal(
            "sageconnected-agent-update/v1\n1.2.0\n" + Sha,
            Encoding.UTF8.GetString(UpdateVerifier.SignedMessage("1.2.0", Sha.ToUpperInvariant())));
    }

    [Fact]
    public async Task Computes_the_file_hash()
    {
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "hola");
            string hash = await UpdateVerifier.ComputeSha256Async(path, CancellationToken.None);
            Assert.Equal("b221d9dbb083a7f33428d7c2a3c3198ae925614d70210e28716ccaa7cd4ddb79", hash);
            Assert.True(UpdateVerifier.HashesEqual(hash, hash.ToUpperInvariant()));
            Assert.False(UpdateVerifier.HashesEqual(hash, Sha));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static (string PublicKey, Func<byte[], string> Sign) NewKey()
    {
        var privateKey = new Ed25519PrivateKeyParameters(new SecureRandom());
        string publicKey = Convert.ToBase64String(privateKey.GeneratePublicKey().GetEncoded());
        return (publicKey, message =>
        {
            var signer = new Ed25519Signer();
            signer.Init(true, privateKey);
            signer.BlockUpdate(message, 0, message.Length);
            return Convert.ToBase64String(signer.GenerateSignature());
        });
    }
}

public sealed class UpdateInstallerTests : IDisposable
{
    private static readonly Version V1 = new(1, 0, 0);
    private static readonly Version V2 = new(1, 1, 0);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "scon-update-tests", Guid.NewGuid().ToString("N"));
    private readonly string _executable;
    private readonly string _staged;
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero));
    private readonly UpdateInstaller _installer;

    public UpdateInstallerTests()
    {
        Directory.CreateDirectory(_directory);
        _executable = Path.Combine(_directory, "SageConnectedAgent.exe");
        _staged = Path.Combine(_directory, "staged.exe");
        File.WriteAllText(_executable, "version 1");
        File.WriteAllText(_staged, "version 2");
        _installer = new UpdateInstaller(new AgentPaths(_directory, _directory), NullLogger<UpdateInstaller>.Instance, _clock, _executable);
    }

    [Fact]
    public void Swap_then_confirm_keeps_the_new_version()
    {
        _installer.ApplyStaged(_staged, V2, V1);
        Assert.Equal("version 2", File.ReadAllText(_executable));
        Assert.Equal("version 1", File.ReadAllText(_executable + ".old"));
        Assert.False(File.Exists(_staged));

        _clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(UpdateStartupDecision.AwaitingConfirmation, _installer.OnStartup(V2));
        Assert.Equal(_clock.GetUtcNow() + TimeSpan.FromSeconds(90), _installer.ConfirmationDeadline);

        _installer.Confirm();
        Assert.False(File.Exists(_executable + ".old"));
        Assert.Equal(UpdateStartupDecision.None, _installer.OnStartup(V2));
        Assert.Null(_installer.ConfirmationDeadline);
    }

    [Fact]
    public void Version_that_does_not_connect_in_time_is_rolled_back_and_blocked()
    {
        _installer.ApplyStaged(_staged, V2, V1);
        _clock.Advance(UpdateInstaller.ConfirmationWindow + TimeSpan.FromSeconds(1));

        Assert.Equal(UpdateStartupDecision.RolledBack, _installer.OnStartup(V2));

        Assert.Equal("version 1", File.ReadAllText(_executable));
        Assert.Equal("version 2", File.ReadAllText(_executable + ".failed"));
        Assert.True(_installer.IsBlocked(V2));
        Assert.False(_installer.IsBlocked(V1));
        Assert.Equal(UpdateStartupDecision.None, _installer.OnStartup(V1));
        Assert.True(_installer.IsBlocked(V2)); // El bloqueo sobrevive al arranque de la versión anterior.
    }

    [Fact]
    public void Explicit_rollback_restores_the_previous_executable()
    {
        _installer.ApplyStaged(_staged, V2, V1);
        _installer.Rollback("prueba");
        Assert.Equal("version 1", File.ReadAllText(_executable));
        Assert.True(_installer.IsBlocked(V2));
    }

    [Fact]
    public void Startup_of_another_version_clears_a_pending_update()
    {
        _installer.ApplyStaged(_staged, V2, V1);
        Assert.Equal(UpdateStartupDecision.None, _installer.OnStartup(V1));
        Assert.Null(_installer.ConfirmationDeadline);
    }

    [Fact]
    public void Four_part_assembly_versions_match_the_three_part_update_state()
    {
        // La versión del ensamblado tiene cuatro componentes (1.1.0.0); el estado guarda "1.1.0".
        _installer.ApplyStaged(_staged, V2, V1);
        Assert.Equal(UpdateStartupDecision.AwaitingConfirmation, _installer.OnStartup(new Version(1, 1, 0, 0)));

        _installer.Rollback("prueba");
        Assert.True(_installer.IsBlocked(new Version(1, 1, 0, 0)));
    }

    [Fact]
    public void Agent_version_always_has_three_components()
    {
        Assert.Equal(-1, AgentInfo.Version.Revision);
        Assert.Equal(AgentInfo.VersionText, AgentInfo.Version.ToString());
        Assert.Equal(new Version(2, 3, 4), AgentInfo.Normalize(new Version(2, 3, 4, 5)));
        Assert.Equal(new Version(2, 3, 0), AgentInfo.Normalize(new Version(2, 3)));
    }

    [Fact]
    public void Nothing_to_do_without_update_state()
    {
        Assert.Equal(UpdateStartupDecision.None, _installer.OnStartup(V1));
        Assert.False(_installer.IsBlocked(V2));
    }

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;

        public ManualTimeProvider(DateTimeOffset now)
        {
            _now = now;
        }

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
