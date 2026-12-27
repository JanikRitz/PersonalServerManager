using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace PersonalServerManager.Tests;

public sealed class TileImageTests
{
    [Fact]
    public async Task UploadAndServeRequireAuthenticationAndAntiforgeryAndOverwrite()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"psm-tile-test-{Guid.NewGuid():N}");
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
            builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
            builder.Services.AddAuthorization();
            builder.Services.AddAntiforgery(options => options.HeaderName = "X-CSRF");
            builder.Services.AddSingleton(new TileImageStore(directory));
            await using var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseAntiforgery();
            app.MapGet("/token", (HttpContext context, IAntiforgery antiforgery) =>
                antiforgery.GetAndStoreTokens(context).RequestToken!).RequireAuthorization();
            app.MapTileImageEndpoints();
            await app.StartAsync();
            var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            using var client = new HttpClient { BaseAddress = address };
            var id = Guid.NewGuid();
            var path = $"/uploads/{id:D}.png";
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
            client.DefaultRequestHeaders.Add("X-Test-Authentication", "yes");
            using var missingToken = await Upload(client, id, [1], "image/png");
            Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);
            var token = await client.GetStringAsync("/token");
            client.DefaultRequestHeaders.Add("X-CSRF", token);
            using var first = await Upload(client, id, [137, 80, 78, 71], "image/png");
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal(new byte[] { 137, 80, 78, 71 }, await File.ReadAllBytesAsync(Path.Combine(directory, "uploads", $"{id:D}.png")));
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("image/png", response.Content.Headers.ContentType!.MediaType);
            Assert.Equal(new byte[] { 137, 80, 78, 71 }, await response.Content.ReadAsByteArrayAsync());
            using var second = await Upload(client, id, [1, 2, 3], "image/png");
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
            Assert.Equal(new byte[] { 1, 2, 3 }, await client.GetByteArrayAsync(path));
            using var tooLarge = await Upload(client, id, new byte[TileImageStore.MaxSize + 1], "image/png");
            Assert.Equal(HttpStatusCode.BadRequest, tooLarge.StatusCode);
            using var wrongType = await Upload(client, id, [1], "text/plain");
            Assert.Equal(HttpStatusCode.BadRequest, wrongType.StatusCode);
            Assert.Equal(new byte[] { 1, 2, 3 }, await client.GetByteArrayAsync(path));
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/uploads/{Guid.NewGuid():D}.png")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/uploads/nested/file.png")).StatusCode);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("image/svg+xml", ".svg", "image/svg+xml")]
    [InlineData("image/webp", ".webp", "image/webp")]
    [InlineData("image/jpeg", ".jpg", "image/jpeg")]
    [InlineData("image/gif", ".gif", "image/gif")]
    public async Task StoreUsesContentTypeForExtension(string inputType, string extension, string outputType)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"psm-tile-test-{Guid.NewGuid():N}");
        try
        {
            var store = new TileImageStore(directory);
            var id = Guid.NewGuid();
            var url = await store.SaveAsync(id, inputType, 1, new MemoryStream([1]));
            Assert.Equal($"/uploads/{id:D}{extension}", url);
            using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            var context = new DefaultHttpContext { RequestServices = services };
            await store.Serve(Path.GetFileName(url), context).ExecuteAsync(context);
            Assert.Equal(outputType, context.Response.ContentType);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task StoreRejectsStreamExceedingDeclaredLengthWithoutOverwriting()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"psm-tile-test-{Guid.NewGuid():N}");
        try
        {
            var store = new TileImageStore(directory);
            var id = Guid.NewGuid();
            await store.SaveAsync(id, "image/png", 1, new MemoryStream([42]));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.SaveAsync(id, "image/png", 1, new MemoryStream(new byte[TileImageStore.MaxSize + 1])));
            Assert.Equal(new byte[] { 42 }, await File.ReadAllBytesAsync(Path.Combine(directory, "uploads", $"{id:D}.png")));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<HttpResponseMessage> Upload(HttpClient client, Guid id, byte[] bytes, string contentType)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, "file", "image.png");
        return await client.PostAsync($"/uploads/{id:D}", form);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers["X-Test-Authentication"] != "yes")
                return Task.FromResult(AuthenticateResult.NoResult());
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "test")], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
