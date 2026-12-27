namespace PersonalServerManager;

public sealed class TileImageStore(string dataDirectory)
{
    public const long MaxSize = 2 * 1024 * 1024;
    private readonly string _directory = Path.Combine(dataDirectory, "uploads");

    private static string? Extension(string contentType) => contentType.ToLowerInvariant() switch
    {
        "image/png" => ".png",
        "image/svg+xml" => ".svg",
        "image/webp" => ".webp",
        "image/jpeg" => ".jpg",
        "image/gif" => ".gif",
        _ => null
    };

    public async Task<string> SaveAsync(Guid id, string contentType, long size, Stream input, CancellationToken cancellationToken = default)
    {
        var extension = Extension(contentType) ?? throw new InvalidDataException("Choose a PNG, SVG, WebP, JPEG, or GIF image.");
        if (size > MaxSize || size <= 0)
            throw new InvalidDataException("Image must be nonempty and no larger than 2 MB.");

        Directory.CreateDirectory(_directory);
        var name = $"{id:D}{extension}";
        var path = Path.Combine(_directory, name);
        var temporary = Path.Combine(_directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long total = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += count;
                    if (total > MaxSize) throw new InvalidDataException("Image must be no larger than 2 MB.");
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                }
                if (total == 0) throw new InvalidDataException("Image must be nonempty.");
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return $"/uploads/{name}";
    }

    public IResult Serve(string name, HttpContext context)
    {
        var extension = Path.GetExtension(name);
        var contentType = extension.ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".svg" => "image/svg+xml",
            ".webp" => "image/webp",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".ico" => "image/x-icon",
            _ => null
        };
        if (contentType is null || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "D", out _)
            || name != Path.GetFileName(name))
            return Results.NotFound();

        try
        {
            var file = new FileStream(Path.Combine(_directory, name), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            return Results.Stream(file, contentType);
        }
        catch (FileNotFoundException) { return Results.NotFound(); }
        catch (DirectoryNotFoundException) { return Results.NotFound(); }
    }
}

public static class TileImageEndpoints
{
    public static void MapTileImageEndpoints(this WebApplication app)
    {
        app.MapGet("/uploads/{name}", (string name, TileImageStore store, HttpContext context) => store.Serve(name, context))
            .RequireAuthorization();
        app.MapPost("/uploads/{id:guid}", async (Guid id, IFormFile file, TileImageStore store, CancellationToken cancellationToken) =>
        {
            try
            {
                await using var stream = file.OpenReadStream();
                return Results.Ok(await store.SaveAsync(id, file.ContentType, file.Length, stream, cancellationToken));
            }
            catch (InvalidDataException exception) { return Results.BadRequest(exception.Message); }
        }).RequireAuthorization();
    }
}
