using System.Text.Json;
using System.Text.RegularExpressions;
using Mcm.CaseManager.Security;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Mcm.CaseManager.Tests;

/// <summary>Checks of the non-negotiable rules that can be checked mechanically.</summary>
[TestClass]
public sealed partial class GuardrailTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    /// <summary>
    /// AI-1: no AI libraries, services or SDKs, directly or as a dependency of something else.
    /// </summary>
    [TestMethod]
    public void NoAiPackagesAreReferenced()
    {
        string[] forbidden =
        [
            "OpenAI", "Azure.AI.", "Microsoft.SemanticKernel", "Microsoft.Extensions.AI", "Microsoft.ML",
            "Anthropic", "LangChain", "OllamaSharp", "Ollama", "LLamaSharp", "Google.Cloud.AIPlatform",
            "Mscc.GenerativeAI", "Microsoft.Agents", "AWSSDK.BedrockRuntime", "Mistral", "Cohere",
            "HuggingFace", "Microsoft.KernelMemory", "Azure.Search.Documents",
        ];

        var assetFiles = Directory.GetFiles(Path.Combine(RepoRoot, "src"), "project.assets.json", SearchOption.AllDirectories);
        Assert.IsNotEmpty(assetFiles, "Build the solution first: no project.assets.json found.");

        var found = new List<string>();
        foreach (var file in assetFiles)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            foreach (var library in doc.RootElement.GetProperty("libraries").EnumerateObject())
            {
                var id = library.Name.Split('/')[0];
                if (forbidden.Any(f => id.StartsWith(f, StringComparison.OrdinalIgnoreCase)))
                    found.Add($"{id} (in {Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(file)))})");
            }
        }

        Assert.IsEmpty(found, "AI packages are not allowed (AI-1): " + string.Join(", ", found));
    }

    /// <summary>
    /// The Aspire AppHost (dev/) is a development tool: the app never references Aspire. Aspire's
    /// hosting packages bring AI-related libraries for its own tooling, which must never reach
    /// the product (AI-1).
    /// </summary>
    [TestMethod]
    public void AspireStaysDevelopmentOnly()
    {
        var assetFiles = Directory.GetFiles(Path.Combine(RepoRoot, "src"), "project.assets.json", SearchOption.AllDirectories);
        Assert.IsNotEmpty(assetFiles, "Build the solution first: no project.assets.json found.");
        var found = new List<string>();
        foreach (var file in assetFiles)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            foreach (var library in doc.RootElement.GetProperty("libraries").EnumerateObject())
                if (library.Name.StartsWith("Aspire.", StringComparison.OrdinalIgnoreCase))
                    found.Add(library.Name);
        }
        Assert.IsEmpty(found, "Aspire is for development only (dev/): " + string.Join(", ", found));
    }

    /// <summary>SEC-6: everything the browser loads is served by the app.</summary>
    [TestMethod]
    public void NoThirdPartyFrontEndAssets()
    {
        var web = Path.Combine(RepoRoot, "src", "Mcm.CaseManager");
        var files = Directory.GetFiles(web, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".razor", StringComparison.Ordinal) || f.EndsWith(".html", StringComparison.Ordinal)
                        || f.EndsWith(".cshtml", StringComparison.Ordinal) || f.EndsWith(".css", StringComparison.Ordinal)
                        || f.EndsWith(".js", StringComparison.Ordinal))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

        var offenders = new List<string>();
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            if (ExternalReference().IsMatch(text))
                offenders.Add(Path.GetRelativePath(web, file));
        }

        Assert.IsEmpty(offenders, "External front-end references found (SEC-6): " + string.Join(", ", offenders));
    }

    [GeneratedRegex("""(?:\b(?:src|href|action)\s*=\s*["']\s*(?:https?:)?//)|(?:url\(\s*["']?\s*(?:https?:)?//)|(?:@import\s+["'](?:https?:)?//)""", RegexOptions.IgnoreCase)]
    private static partial Regex ExternalReference();

    /// <summary>SEC-7 and SEC-6: no-store caching and a strict content security policy.</summary>
    [TestMethod]
    public async Task ResponsesAreNotCachedAndCarrySecurityHeaders()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        app.UseMiddleware<SecurityHeadersMiddleware>();
        app.MapGet("/page", () => "a page");
        app.MapGet("/asset.css", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "max-age=31536000, immutable";
            return "body{}";
        });
        await app.StartAsync();
        using var client = app.GetTestClient();

        using var page = await client.GetAsync(new Uri("/page", UriKind.Relative));
        Assert.Contains("no-store", page.Headers.CacheControl!.ToString());
        Assert.AreEqual(SecurityHeadersMiddleware.ContentSecurityPolicy,
            page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.AreEqual("DENY", page.Headers.GetValues("X-Frame-Options").Single());

        using var asset = await client.GetAsync(new Uri("/asset.css", UriKind.Relative));
        Assert.DoesNotContain("no-store", asset.Headers.CacheControl!.ToString());
    }

    /// <summary>Another site can't sign people out: sign-out needs the page's antiforgery token.</summary>
    [TestMethod]
    public async Task SignOutWithoutAnAntiforgeryTokenIsRefused()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAntiforgery();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
        builder.Services.AddSingleton(TestDatabase.AppDataSource);
        builder.Services.AddSingleton<McmEnvironment>();
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAntiforgery();
        app.MapSignInEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.PostAsync(new Uri("/sign-out", UriKind.Relative),
            new FormUrlEncodedContent([]));

        Assert.AreEqual(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Mcm.CaseManager.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
