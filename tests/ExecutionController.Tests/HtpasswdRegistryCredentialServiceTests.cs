using System.Security.Cryptography;
using System.Text;
using ExecutionController.Registry;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ExecutionController.Tests;

/// <summary>
/// HtpasswdRegistryCredentialService reads/writes a real file (there's no file-access abstraction to
/// fake - it's a plain constructor-injected path, see HtpasswdRegistryCredentialServiceOptions). Per
/// the task's guidance this is legitimate to exercise against a real temp file rather than needing a
/// fake: it's local disk I/O in a unit test, not a network call or a live external dependency. Each
/// test uses its own temp file (Directory.CreateDirectory(Path.GetTempPath()) is always available) and
/// deletes it afterwards. Covers KA-04's "overwrite, never accumulate" and "password never persisted"
/// guarantees.
/// </summary>
public sealed class HtpasswdRegistryCredentialServiceTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"htpasswd-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (File.Exists(_path))
        {
            File.Delete(_path);
        }
    }

    private HtpasswdRegistryCredentialService CreateSut(string? path) =>
        new(Options.Create(new HtpasswdRegistryCredentialServiceOptions { HtpasswdPath = path ?? _path }),
            NullLogger<HtpasswdRegistryCredentialService>.Instance);

    private static string ExpectedHash(string plaintext) =>
        "{SHA}" + Convert.ToBase64String(SHA1.HashData(Encoding.UTF8.GetBytes(plaintext)));

    [Fact]
    public async Task RotateCredentialAsync_WhenPathNotConfigured_Throws()
    {
        var sut = CreateSut(path: string.Empty);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.RotateCredentialAsync("alice", "pw", CancellationToken.None));
    }

    [Fact]
    public async Task RotateCredentialAsync_WhenFileDoesNotExist_CreatesItWithTheNewLine()
    {
        var sut = CreateSut(_path);

        await sut.RotateCredentialAsync("alice", "s3cret", CancellationToken.None);

        var lines = await File.ReadAllLinesAsync(_path);
        Assert.Equal([$"alice:{ExpectedHash("s3cret")}"], lines);
    }

    [Fact]
    public async Task RotateCredentialAsync_ForExistingUser_OverwritesInPlace_NeverAccumulating()
    {
        var sut = CreateSut(_path);
        await sut.RotateCredentialAsync("alice", "first-password", CancellationToken.None);

        await sut.RotateCredentialAsync("alice", "second-password", CancellationToken.None);

        var lines = await File.ReadAllLinesAsync(_path);
        Assert.Equal([$"alice:{ExpectedHash("second-password")}"], lines);
    }

    [Fact]
    public async Task RotateCredentialAsync_PreservesOtherUsersLines()
    {
        await File.WriteAllLinesAsync(_path, [$"bob:{ExpectedHash("bobs-password")}"]);
        var sut = CreateSut(_path);

        await sut.RotateCredentialAsync("alice", "alices-password", CancellationToken.None);

        var lines = await File.ReadAllLinesAsync(_path);
        Assert.Equal(2, lines.Length);
        Assert.Contains($"bob:{ExpectedHash("bobs-password")}", lines);
        Assert.Contains($"alice:{ExpectedHash("alices-password")}", lines);
    }

    [Fact]
    public async Task RotateCredentialAsync_NeverPersistsThePlaintextPassword()
    {
        var sut = CreateSut(_path);

        await sut.RotateCredentialAsync("alice", "super-secret-plaintext", CancellationToken.None);

        var contents = await File.ReadAllTextAsync(_path);
        Assert.DoesNotContain("super-secret-plaintext", contents);
    }
}
