using System.Security.Cryptography;
using System.Text;
using Aneiang.Yarp.Dashboard.Infrastructure.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public sealed class JwtSecretProviderTests
{
    // All strings and paths in this file are synthetic. Do not use deployed
    // ContentRootPaths or inspect the repository's preexisting key files.
    private const string Legacy = " fixture-legacy-密钥 ";
    private const string Configured = " fixture-explicit-configured-key ";
    private const string Proposed = " fixture-concurrent-proposed-key ";

    [Fact]
    public void ExplicitConfigurationTakesPriorityWithoutReadingOrRewritingInvalidFile()
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.FilePath, "fixture-sensitive-marker-not-json");
        var before = fixture.Hash();
        var provider = fixture.Provider();
        AssertSameSecret(Configured, provider.GetSecret(Configured));
        // As on the old provider, the first successfully resolved value is
        // sticky on that instance, even if later configuration differs.
        AssertSameSecret(Configured, provider.GetSecret(Proposed));
        fixture.AssertUnchanged(before);
    }

    [Fact]
    public void LegacyBomWhitespaceAndFilePrecedenceArePreserved()
    {
        using var fixture = new Fixture();
        fixture.WriteLegacy(Legacy, Encoding.Unicode);
        var before = fixture.Hash();
        var provider = fixture.Provider();
        AssertSameSecret(Legacy, provider.GetSecret("  "));
        AssertSameSecret(Legacy, provider.GetSecret(Configured));
        fixture.AssertUnchanged(before);
    }

    [Theory]
    [InlineData("")]
    [InlineData("fixture-sensitive-marker-broken-json")]
    [InlineData("[]")]
    [InlineData("{\"secret\":null}")]
    [InlineData("{\"secret\":17}")]
    [InlineData("{\"secret\":\"  \"}")]
    [InlineData("{\"other\":\"fixture-sensitive-marker\"}")]
    [InlineData("{\"secret\":\"fixture-sensitive-marker\\uD800\"}")]
    public void ExistingInvalidFileFailsClosedWithoutRotationOrCache(string payload)
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.FilePath, payload);
        var before = fixture.Hash();
        var provider = fixture.Provider();
        var failure = Assert.Throws<InvalidOperationException>(() => provider.GetSecret(null));
        Assert.DoesNotContain("fixture-sensitive-marker", failure.Message);
        Assert.Contains("The existing key was not rotated.", failure.Message);
        Assert.Null(failure.InnerException);
        fixture.AssertUnchanged(before);
        // Failure was not cached; an explicit configuration remains usable.
        AssertSameSecret(Configured, provider.GetSecret(Configured));
        fixture.AssertUnchanged(before);
    }

    [Fact]
    public void FirstCreationIsValidAcrossRestartAndDoesNotLeaveTemporaryFiles()
    {
        using var fixture = new Fixture();
        var first = fixture.Provider().GetSecret(null);
        Assert.Equal(32, Convert.FromBase64String(first).Length);
        var hash = fixture.Hash();
        var second = fixture.Provider().GetSecret(null);
        AssertSameSecret(first, second);
        var token = DashboardJwtHelper.GenerateToken("fixture-restart", first);
        var validated = DashboardJwtHelper.ValidateToken(token, second);
        Assert.True(validated.Valid);
        Assert.Equal("fixture-restart", validated.Username);
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(fixture.FilePath);
            Assert.Equal(0, (int)(mode &
                (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                 UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)));
        }
        fixture.AssertUnchanged(hash);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SimultaneousThreadsUseOnePersistedKey(bool independentProviders)
    {
        using var fixture = new Fixture();
        var shared = fixture.Provider();
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readers = Enumerable.Range(0, 12).Select(_ => Task.Run(async () =>
        {
            var provider = independentProviders ? fixture.Provider() : shared;
            await go.Task;
            return provider.GetSecret(null);
        })).ToArray();
        go.SetResult();
        var secrets = await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(20));
        var persisted = fixture.Provider().GetSecret(null);
        foreach (var secret in secrets)
            AssertSameSecret(persisted, secret);
        fixture.AssertNoTemps();
    }

    [Fact]
    public void AtomicPublishUsesExistingConcurrentWinnerAndCleansOwnTemp()
    {
        using var fixture = new Fixture();
        fixture.WriteLegacy(Legacy, Encoding.UTF8);
        var before = fixture.Hash();
        // Directly exercise the actual production publish stage as if another
        // process had created the file after the first absence check.
        AssertSameSecret(Legacy, fixture.Provider().PublishGeneratedSecret(Proposed));
        fixture.AssertUnchanged(before);
    }

    [Fact]
    public void InvalidConcurrentWinnerIsNotOverwrittenAndTempIsRemoved()
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.FilePath, "fixture-sensitive-marker-invalid-winner");
        var before = fixture.Hash();
        var failure = Assert.Throws<InvalidOperationException>(
            () => fixture.Provider().PublishGeneratedSecret(Proposed));
        Assert.DoesNotContain("fixture-sensitive-marker", failure.Message);
        fixture.AssertUnchanged(before);
    }

    [Fact]
    public void DirectoryAtPublishTargetCannotBeReplacedAndTempIsRemoved()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(fixture.FilePath);
        Assert.Throws<InvalidOperationException>(() => fixture.Provider().PublishGeneratedSecret(Proposed));
        Assert.True(Directory.Exists(fixture.FilePath));
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.FilePath));
        fixture.AssertNoTemps();
    }

    [Fact]
    public void MissingStorageAfterConstructionCannotReturnEphemeralKey()
    {
        using var fixture = new Fixture();
        var provider = fixture.Provider();
        Directory.Delete(fixture.DataPath); // exact, empty fixture directory
        Assert.Throws<InvalidOperationException>(() => provider.GetSecret(null));
        Assert.False(Directory.Exists(fixture.DataPath));
        AssertSameSecret(Configured, provider.GetSecret(Configured));
    }

    [Fact]
    public void LockedExistingFileFailsClosedOnWindowsAndCanRetryWithoutRotation()
    {
        if (!OperatingSystem.IsWindows()) return; // Windows file-share error injection.
        using var fixture = new Fixture();
        fixture.WriteLegacy(Legacy, Encoding.UTF8);
        var before = fixture.Hash();
        var provider = fixture.Provider();
        using (var held = new FileStream(fixture.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<InvalidOperationException>(() => provider.GetSecret(null));
            fixture.AssertNoTemps();
        }
        fixture.AssertUnchanged(before);
        AssertSameSecret(Legacy, provider.GetSecret(null));
        fixture.AssertUnchanged(before);
    }

    [Fact]
    public void PublishedFileIsReadableWhileWindowsRenameHandleIsClosing()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var pending = Path.Combine(fixture.DataPath, "controlled-rename.tmp");
        File.WriteAllText(pending, System.Text.Json.JsonSerializer.Serialize(new { secret = Legacy }), Encoding.Unicode);
        // An in-flight rename may expose its new path before Windows closes the
        // DELETE-access handle. Hold exactly that access, with no writer.
        using (var handle = OpenRenameFixtureHandle(pending, 0x10000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero))
        {
            Assert.False(handle.IsInvalid);
            File.Move(pending, fixture.FilePath, overwrite: false);
            AssertSameSecret(Legacy, fixture.Provider().GetSecret(null));
        }
        AssertSameSecret(Legacy, fixture.Provider().GetSecret(null));
        fixture.AssertNoTemps();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle OpenRenameFixtureHandle(
        string path, uint access, uint share, IntPtr securityAttributes, uint disposition, uint flags, IntPtr template);

    private static void AssertSameSecret(string expected, string actual)
        => Assert.True(StringComparer.Ordinal.Equals(expected, actual), "Synthetic signing keys differ");

    private sealed class Fixture : IDisposable
    {
        private readonly string _tempRoot = Path.GetFullPath(Path.GetTempPath());
        private readonly string _root;
        internal string DataPath => Path.Combine(_root, "Data");
        internal string FilePath => Path.Combine(DataPath, ".jwt-secret");

        internal Fixture()
        {
            _root = Path.GetFullPath(Path.Combine(_tempRoot, "yarp-jwt-fixture-" + Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(DataPath);
        }
        internal JwtSecretProvider Provider()
            => new(new SyntheticEnvironment { ContentRootPath = _root }, NullLogger<JwtSecretProvider>.Instance);
        internal void WriteLegacy(string secret, Encoding encoding)
            => File.WriteAllText(FilePath, System.Text.Json.JsonSerializer.Serialize(new { secret }), encoding);
        internal byte[] Hash() => SHA256.HashData(File.ReadAllBytes(FilePath));
        internal void AssertUnchanged(byte[] before)
        {
            Assert.True(CryptographicOperations.FixedTimeEquals(before, Hash()), "Synthetic key file changed");
            AssertNoTemps();
        }
        internal void AssertNoTemps()
            => Assert.Empty(Directory.EnumerateFileSystemEntries(DataPath, ".jwt-secret.*.tmp"));

        public void Dispose()
        {
            var prefix = Path.TrimEndingDirectorySeparator(_tempRoot) + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!_root.StartsWith(prefix, comparison) ||
                !Path.GetFileName(_root).StartsWith("yarp-jwt-fixture-", StringComparison.Ordinal))
                throw new InvalidOperationException("Fixture cleanup root was not owned");
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class SyntheticEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "JwtSecretProviderTests";
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}