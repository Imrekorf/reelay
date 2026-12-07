using System.IO.Compression;
using System.Text;
using Reelay.Extensions.Installing;
using Reelay.Extensions.Repositories;

namespace Reelay.Extensions.Tests;

public sealed class RepositoryTests
{
    [Theory]
    [InlineData("https://github.com/owner/repo", "https://raw.githubusercontent.com/owner/repo/repo/")]
    [InlineData("https://github.com/owner/repo.git", "https://raw.githubusercontent.com/owner/repo/repo/")]
    [InlineData("https://github.com/owner/repo/", "https://raw.githubusercontent.com/owner/repo/repo/")]
    [InlineData("https://example.com/reelay/index.json", "https://example.com/reelay/")]
    public void Source_accepts_github_repositories_and_index_urls(string url, string baseUrl)
    {
        Assert.Equal(baseUrl, RepositorySource.Parse(url).BaseUrl.ToString());
    }

    [Theory]
    [InlineData("http://github.com/owner/repo")]
    [InlineData("https://github.com/owner")]
    [InlineData("https://github.com/owner/repo/tree/main")]
    [InlineData("https://example.com/reelay/")]
    [InlineData("https://user:pass@example.com/index.json")]
    [InlineData("file:///etc/index.json")]
    public void Source_refuses_other_urls(string url)
    {
        Assert.Throws<FormatException>(() => RepositorySource.Parse(url));
    }

    [Fact]
    public void Token_reads_through_the_github_api()
    {
        var source = RepositorySource.Parse("https://github.com/owner/repo");

        Assert.Equal("https://api.github.com/repos/owner/repo/contents/extensions/a-1.0.0.zip?ref=repo", source.FileUrl("extensions/a-1.0.0.zip", withToken: true).ToString());
        Assert.Equal("https://raw.githubusercontent.com/owner/repo/repo/index.json", source.FileUrl("index.json", withToken: false).ToString());
    }

    [Fact]
    public void Verified_index_names_its_key()
    {
        using var repository = new TestRepository().Publish("1.0.0");

        var index = IndexVerifier.Verify(Fetched(repository), Pem(repository));

        Assert.Equal(repository.KeyId, index.KeyId);
        Assert.Equal("ping", Assert.Single(index.Extensions).Id);
    }

    [Fact]
    public void Changed_index_fails_the_signature()
    {
        using var repository = new TestRepository().Publish("1.0.0");
        var json = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(repository.Files["index.json"]).Replace("ping.example", "evil.example"));

        Assert.Throws<ExtensionException>(() => IndexVerifier.Verify(new FetchedIndex(json, Text(repository, "index.json.sig")), Pem(repository)));
    }

    [Theory]
    [InlineData("\"url\": \"extensions/ping-1.0.0.zip\"", "\"url\": \"../ping.zip\"")]
    [InlineData("\"url\": \"extensions/ping-1.0.0.zip\"", "\"url\": \"https://evil.example/ping.zip\"")]
    [InlineData("\"id\": \"ping\"", "\"id\": \"../ping\"")]
    [InlineData("\"formatVersion\": 1", "\"formatVersion\": 2")]
    [InlineData("\"ping.example\"", "\"ping example\"")]
    public void Signed_but_invalid_index_is_refused(string from, string to)
    {
        using var repository = new TestRepository().Publish("1.0.0");
        var json = Encoding.UTF8.GetBytes(Indented(repository).Replace(from, to));
        Assert.NotEqual(Indented(repository), Encoding.UTF8.GetString(json));

        Assert.Throws<ExtensionException>(() => IndexVerifier.Verify(new FetchedIndex(json, repository.Sign(json)), Pem(repository)));
    }

    [Fact]
    public void Older_sequence_is_refused()
    {
        using var repository = new TestRepository().Publish("1.0.0");
        var index = IndexVerifier.Verify(Fetched(repository), Pem(repository));

        IndexVerifier.CheckSequence(index, 1);
        Assert.Throws<ExtensionException>(() => IndexVerifier.CheckSequence(index, 2));
    }

    [Fact]
    public void Package_entries_outside_the_folder_are_refused()
    {
        var target = Path.Combine(Path.GetTempPath(), $"rx-unpack-{Guid.NewGuid():N}");
        var package = Zip(("../escaped.dll", "x"));

        Assert.Throws<ExtensionException>(() => PackageExtractor.Extract(package, target));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(target)!, "escaped.dll")));
    }

    [Fact]
    public void Package_unpacks_readable_files_with_a_stable_hash()
    {
        var target = Directory.CreateTempSubdirectory("rx-unpack-").FullName;
        try
        {
            PackageExtractor.Extract(Zip(("a.dll", "a"), ("lib/b.dll", "b")), Path.Combine(target, "one"));
            PackageExtractor.Extract(Zip(("lib/b.dll", "b"), ("a.dll", "a")), Path.Combine(target, "two"));

            Assert.Equal("b", File.ReadAllText(Path.Combine(target, "one", "lib", "b.dll")));
            Assert.Equal(ContentHash.Of(Path.Combine(target, "one")), ContentHash.Of(Path.Combine(target, "two")));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                    File.GetUnixFileMode(Path.Combine(target, "one", "a.dll")));
        }
        finally
        {
            Directory.Delete(target, recursive: true);
        }
    }

    [Theory]
    [InlineData("vidrock.net", true)]
    [InlineData("VIDROCK.NET", true)]
    [InlineData("cdn.vidrock.net", true)]
    [InlineData("vidrock.net.evil.example", false)]
    [InlineData("evilvidrock.net", false)]
    public void Allowlist_matches_hosts_and_subdomains(string host, bool allowed)
    {
        Assert.Equal(allowed, new HostAllowlist(["vidrock.net", "*.vidrock.net"]).Allows(host));
    }

    [Fact]
    public void Allowlist_adds_hosts_of_url_settings()
    {
        var allowlist = new HostAllowlist(["a.example"]).WithUrlHostsOf(["https://b.example/path", "not a url", null, "ftp://c.example"]);

        Assert.True(allowlist.Allows("b.example"));
        Assert.False(allowlist.Allows("c.example"));
    }

    private static FetchedIndex Fetched(TestRepository repository) => new(repository.Files["index.json"], Text(repository, "index.json.sig"));

    private static string Pem(TestRepository repository) => Text(repository, "publicKey.pem");

    private static string Text(TestRepository repository, string file) => Encoding.UTF8.GetString(repository.Files[file]);

    private static string Indented(TestRepository repository) =>
        System.Text.Json.JsonSerializer.Serialize(System.Text.Json.JsonDocument.Parse(repository.Files["index.json"]), new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

    private static byte[] Zip(params (string Name, string Content)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in entries)
                TestRepository.AddEntry(zip, name, Encoding.UTF8.GetBytes(content));
        return buffer.ToArray();
    }
}
