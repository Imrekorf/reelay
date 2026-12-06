using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Reelay.Extensions.Repositories;
using Reelay.Extensions.TestExtension;

namespace Reelay.Extensions.Tests;

/// <summary>
/// A signed extension repository served from memory at <see cref="Url"/>, built like the reelay-extensions
/// publisher builds one. Every change is a new signed index with the next sequence.
/// </summary>
internal sealed class TestRepository : IDisposable
{
    public const string Url = "https://github.com/test/extensions";
    public const string BaseUrl = "https://raw.githubusercontent.com/test/extensions/repo/";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly List<IndexedExtension> _extensions = [];
    private long _sequence;

    public ECDsa Key { get; private set; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public Dictionary<string, byte[]> Files { get; } = new();
    public string? NextKey { get; set; }

    public string KeyId => KeyIdOf(Key);

    /// <summary>Publishes the test extension (provider "ping") as <paramref name="version"/>.</summary>
    public TestRepository Publish(string version, IReadOnlyList<string>? hosts = null, string abi = "1.0", string providerKey = PingProvider.Key)
    {
        var package = Package("ping", version);
        var path = $"extensions/ping-{version}.zip";
        Files[path] = package;
        Files[path + ".sig"] = Encoding.UTF8.GetBytes(Sign(package));
        _extensions.RemoveAll(e => e.Id == "ping");
        _extensions.Add(new IndexedExtension("ping", "Ping", version, abi, hosts ?? ["ping.example"],
            [new IndexedProvider(providerKey, "Ping", true, false)], path, Sha256(package), null, false, null));
        return WriteIndex();
    }

    public TestRepository WriteIndex(long? sequence = null)
    {
        var index = new RepositoryIndex(RepositoryIndex.CurrentFormat, "Test repository", KeyId, sequence ?? ++_sequence,
            DateTimeOffset.UnixEpoch, NextKey, _extensions);
        var json = JsonSerializer.SerializeToUtf8Bytes(index, Json);
        Files["index.json"] = json;
        Files["index.json.sig"] = Encoding.UTF8.GetBytes(Sign(json));
        Files["publicKey.pem"] = Encoding.UTF8.GetBytes(Key.ExportSubjectPublicKeyInfoPem());
        return this;
    }

    /// <summary>Signs from now on with a new key (publicKey.pem changes too once an index is written).</summary>
    public ECDsa RotateKey()
    {
        var previous = Key;
        Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return previous;
    }

    public string Sign(byte[] data) =>
        Convert.ToBase64String(Key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

    public static string KeyIdOf(ECDsa key) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));

    public static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    public static byte[] Package(string id, string version, string assembly = "Reelay.Extensions.TestExtension.dll")
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(zip, assembly, File.ReadAllBytes(typeof(PingProvider).Assembly.Location));
            AddEntry(zip, "extension.json", JsonSerializer.SerializeToUtf8Bytes(new { id, name = "Ping", version, abi = "1.0", assembly }, Json));
        }
        return buffer.ToArray();
    }

    public static void AddEntry(ZipArchive zip, string name, byte[] content)
    {
        using var stream = zip.CreateEntry(name).Open();
        stream.Write(content);
    }

    public HttpClient CreateClient(List<HttpRequestMessage>? requests = null) => new(new Handler(this, requests ?? []));

    public void Dispose() => Key.Dispose();

    private sealed class Handler(TestRepository repository, List<HttpRequestMessage> requests) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requests.Add(request);
            var url = request.RequestUri!.ToString();
            var path = url.StartsWith(BaseUrl, StringComparison.Ordinal) ? url[BaseUrl.Length..] : url;
            return Task.FromResult(repository.Files.TryGetValue(path, out var content)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
