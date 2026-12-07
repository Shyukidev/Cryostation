using System.Net;
using System.Net.Http.Headers;
using Launcher.Infrastructure.Catalog;

namespace Launcher.Infrastructure.Tests;

public sealed class FixtureCatalogHandlerTests
{
    private static readonly UriCreationOptions RawPath = new() { DangerousDisablePathAndQueryCanonicalization = true };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ServesTheCatalogWithAContentHashETag()
    {
        var expected = TestFixtures.CatalogBytes();
        using var invoker = Invoker(TestFixtures.FixtureDirectory);

        using var response = await SendAsync(invoker, FixtureCatalogHandler.CatalogUri);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal($"\"{TestFixtures.Sha256(expected)}\"", response.Headers.ETag?.Tag);
        Assert.False(response.Headers.ETag?.IsWeak);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(expected.Length, response.Content.Headers.ContentLength);
        Assert.Equal(expected, await response.Content.ReadAsByteArrayAsync(Token));
    }

    [Fact]
    public async Task ServesPackagesAsBinaryContent()
    {
        var request = TestFixtures.Request("fixture-sta-sample", "1.0.0");
        using var invoker = Invoker(TestFixtures.FixtureDirectory);

        using var response = await SendAsync(invoker, request.PackageUri);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(File.ReadAllBytes(TestFixtures.PackageFile(request)), await response.Content.ReadAsByteArrayAsync(Token));
    }

    [Fact]
    public async Task ReportsTheMissingFixturePackageAsNotFound()
    {
        var request = TestFixtures.Request("fixture-missing-package", "1.0.0");
        using var invoker = Invoker(TestFixtures.FixtureDirectory);

        using var response = await SendAsync(invoker, request.PackageUri);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AnswersAMatchingConditionalRequestWithNotModified()
    {
        var etag = new EntityTagHeaderValue($"\"{TestFixtures.Sha256(TestFixtures.CatalogBytes())}\"");
        using var invoker = Invoker(TestFixtures.FixtureDirectory);

        using var matching = await SendAsync(invoker, FixtureCatalogHandler.CatalogUri, etag);
        using var any = await SendAsync(invoker, FixtureCatalogHandler.CatalogUri, EntityTagHeaderValue.Any);
        using var other = await SendAsync(invoker, FixtureCatalogHandler.CatalogUri, new EntityTagHeaderValue("\"other\""));

        Assert.Equal(HttpStatusCode.NotModified, matching.StatusCode);
        Assert.Equal(etag.Tag, matching.Headers.ETag?.Tag);
        Assert.Equal(HttpStatusCode.NotModified, any.StatusCode);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("HEAD")]
    public async Task AnswersOnlyGetRequests(string method)
    {
        using var invoker = Invoker(TestFixtures.FixtureDirectory);

        using var response = await SendAsync(invoker, FixtureCatalogHandler.CatalogUri, method: new HttpMethod(method));

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Theory]
    [InlineData("https://fixtures.invalid/catalog.json")]
    [InlineData("https://FIXTURES.INVALID/catalog.json")]
    [InlineData("https://fixtures.invalid:443/catalog.json")]
    [InlineData("https://fixtures.invalid/packages/sample.umod")]
    public async Task ServesRegularFilesInsideTheRoot(string url)
    {
        using var temp = new TemporaryDirectory();
        using var invoker = Invoker(CreateRoot(temp.Path));

        using var response = await SendAsync(invoker, new Uri(url));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("http://fixtures.invalid/catalog.json")]
    [InlineData("https://fixtures.invalid:8443/catalog.json")]
    [InlineData("https://user@fixtures.invalid/catalog.json")]
    [InlineData("https://fixtures.invalid/catalog.json?download=1")]
    [InlineData("https://example.test/catalog.json")]
    [InlineData("https://fixtures.invalid.example.test/catalog.json")]
    [InlineData("https://fixtures.invalid/")]
    [InlineData("https://fixtures.invalid/packages")]
    [InlineData("https://fixtures.invalid/packages/")]
    [InlineData("https://fixtures.invalid/missing.json")]
    [InlineData("https://fixtures.invalid/packages%2Fsample.umod")]
    [InlineData("https://fixtures.invalid/packages%5Csample.umod")]
    [InlineData("https://fixtures.invalid/C:/catalog.json")]
    [InlineData("https://fixtures.invalid//server/share/catalog.json")]
    public async Task ServesNothingOutsideTheFixtureOriginOrForMissingFiles(string url)
    {
        using var temp = new TemporaryDirectory();
        using var invoker = Invoker(CreateRoot(temp.Path));

        using var response = await SendAsync(invoker, new Uri(url));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // These URLs skip .NET's path canonicalization, so the handler's own checks are what
    // stand between the request and the files outside the root.
    [Theory]
    [InlineData("/../secret.txt")]
    [InlineData("/packages/../../secret.txt")]
    [InlineData("/../root-sibling/secret.txt")]
    [InlineData("/./catalog.json")]
    [InlineData("/packages/./sample.umod")]
    [InlineData("/..\\secret.txt")]
    [InlineData("/packages\\sample.umod")]
    [InlineData("/%2E%2E/secret.txt")]
    [InlineData("/..%2Fsecret.txt")]
    [InlineData("/catalog.json.")]
    [InlineData("/catalog.json::$DATA")]
    [InlineData("/CATALO~1.JSO")]
    [InlineData("/CON")]
    public async Task RejectsPathsThatAreNotPlainRelativePaths(string path)
    {
        using var temp = new TemporaryDirectory();
        using var invoker = Invoker(CreateRoot(temp.Path));

        using var response = await SendAsync(invoker, new Uri("https://fixtures.invalid" + path, RawPath));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task DoesNotServeFilesThroughALinkedFolder()
    {
        using var temp = new TemporaryDirectory();
        var root = CreateRoot(temp.Path);
        var outside = Directory.CreateDirectory(Path.Combine(temp.Path, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "catalog.json"), "{}");
        if (!FileSystemLinks.TryCreateDirectoryLink(Path.Combine(root, "linked"), outside))
        {
            Assert.Skip("Neither a directory symbolic link nor a junction can be created here.");
        }

        using var invoker = Invoker(root);

        using var response = await SendAsync(invoker, new Uri(FixtureCatalogHandler.BaseUri, "linked/catalog.json"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task DoesNotServeALinkedFile()
    {
        using var temp = new TemporaryDirectory();
        var root = CreateRoot(temp.Path);
        if (!FileSystemLinks.TryCreateFileLink(Path.Combine(root, "linked.json"), Path.Combine(temp.Path, "secret.txt")))
        {
            Assert.Skip("File symbolic links need Developer Mode or administrator rights here.");
        }

        using var invoker = Invoker(root);

        using var response = await SendAsync(invoker, new Uri(FixtureCatalogHandler.BaseUri, "linked.json"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task ServesARootThatIsItselfALinkedFolder()
    {
        using var temp = new TemporaryDirectory();
        var root = CreateRoot(temp.Path);
        var link = Path.Combine(temp.Path, "root-link");
        if (!FileSystemLinks.TryCreateDirectoryLink(link, root))
        {
            Assert.Skip("Neither a directory symbolic link nor a junction can be created here.");
        }

        using var invoker = Invoker(link);

        using var response = await SendAsync(invoker, FixtureCatalogHandler.CatalogUri);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ReportsAFileItCannotOpenAsNotFound()
    {
        using var temp = new TemporaryDirectory();
        var root = CreateRoot(temp.Path);
        using var invoker = Invoker(root);
        using var locked = new FileStream(Path.Combine(root, "catalog.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        using var response = await SendAsync(invoker, FixtureCatalogHandler.CatalogUri);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public void SupportsSynchronousSends()
    {
        using var invoker = Invoker(TestFixtures.FixtureDirectory);
        using var request = new HttpRequestMessage(HttpMethod.Get, FixtureCatalogHandler.CatalogUri);

        using var response = invoker.Send(request, Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ThrowsWhenTheRequestIsAlreadyCancelled()
    {
        using var invoker = Invoker(TestFixtures.FixtureDirectory);
        using var request = new HttpRequestMessage(HttpMethod.Get, FixtureCatalogHandler.CatalogUri);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invoker.SendAsync(request, cancellation.Token));
    }

    [Theory]
    [InlineData("fixtures")]
    [InlineData("C:fixtures")]
    [InlineData("\\fixtures")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void RequiresAFullyQualifiedDirectory(string? directory)
    {
        Assert.ThrowsAny<ArgumentException>(() => new FixtureCatalogHandler(directory!));
    }

    [Theory]
    [InlineData("https://fixtures.invalid/catalog.json", true)]
    [InlineData("https://FIXTURES.INVALID/packages/a.umod", true)]
    [InlineData("http://fixtures.invalid/catalog.json", true)]
    [InlineData("https://fixtures.invalid.example.test/catalog.json", false)]
    [InlineData("https://example.test/catalog.json", false)]
    [InlineData("catalog.json", false)]
    public void RecognizesTheReservedFixtureHost(string url, bool expected)
    {
        Assert.Equal(expected, FixtureCatalogHandler.IsFixtureHost(new Uri(url, UriKind.RelativeOrAbsolute)));
    }

    [Fact]
    public void UsesTheReservedInvalidTopLevelDomain()
    {
        Assert.Equal("https://fixtures.invalid/", FixtureCatalogHandler.BaseUri.AbsoluteUri);
        Assert.Equal("https://fixtures.invalid/catalog.json", FixtureCatalogHandler.CatalogUri.AbsoluteUri);
    }

    private static HttpMessageInvoker Invoker(string root) => new(new FixtureCatalogHandler(root));

    private static async Task<HttpResponseMessage> SendAsync(
        HttpMessageInvoker invoker,
        Uri uri,
        EntityTagHeaderValue? ifNoneMatch = null,
        HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, uri);
        if (ifNoneMatch is not null)
        {
            request.Headers.IfNoneMatch.Add(ifNoneMatch);
        }

        return await invoker.SendAsync(request, Token);
    }

    /// <summary>Creates <c>root</c> with a catalog and a package, beside files that must never be served.</summary>
    private static string CreateRoot(string parent)
    {
        var root = Path.Combine(parent, "root");
        Directory.CreateDirectory(Path.Combine(root, "packages"));
        File.WriteAllText(Path.Combine(root, "catalog.json"), "{}");
        File.WriteAllBytes(Path.Combine(root, "packages", "sample.umod"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(parent, "secret.txt"), "outside");
        Directory.CreateDirectory(Path.Combine(parent, "root-sibling"));
        File.WriteAllText(Path.Combine(parent, "root-sibling", "secret.txt"), "outside");
        return root;
    }
}
