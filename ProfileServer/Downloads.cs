using Microsoft.AspNetCore.StaticFiles;
using ProfileService;
using System.Text.Json;

namespace ProfileServer;

public static class Downloads {
	private static readonly object _lock = new();
	private static readonly FileExtensionContentTypeProvider ContentTypes = new();
	private static readonly string DownloadsDir = Path.Combine(AppContext.BaseDirectory, "downloads");
	private static readonly string ManifestPath = Path.Combine(DownloadsDir, "manifest.json");

	private static BuildManifest? _cached;
	private static DateTime _cachedWriteUtc;

	public static BuildManifest? GetManifest() {
		if (!File.Exists(ManifestPath)) {
			lock (_lock) {
				_cached = null;
				_cachedWriteUtc = default;
			}
			return null;
		}

		DateTime lastWriteUtc = File.GetLastWriteTimeUtc(ManifestPath);
		lock (_lock) {
			if (_cached is not null && _cachedWriteUtc == lastWriteUtc) {
				return _cached;
			}
		}

		BuildManifest? loaded = null;
		try {
			loaded = JsonSerializer.Deserialize(File.ReadAllText(ManifestPath), SharedFileJsonContext.Default.BuildManifest);
		}
		catch {
			return null;
		}

		if (loaded is not null) {
			lock (_lock) {
				_cached = loaded;
				_cachedWriteUtc = lastWriteUtc;
			}
			Config.SetBuildVersions(loaded.ServiceVersion, loaded.ToastVersion, loaded.ClientBuildCode);
		}

		return loaded;
	}

	public static IResult GetManifestResult(HttpContext ctx) {
		var manifest = GetManifest();
		if (manifest is null) {
			return Results.NotFound();
		}

		string etag = $"\"m-{manifest.ServerBuildCode}-{manifest.ClientBuildCode}\"";
		return Extensions.JsonWithETag(ctx, etag, () => manifest);
	}

	public static IResult GetFileResult(HttpContext ctx, string key) {
		if (string.IsNullOrWhiteSpace(key)) {
			return Results.NotFound();
		}

		var manifest = GetManifest();
		if (manifest is null) {
			return Results.NotFound();
		}

		BuildArtifactFile? artifact = null;
		foreach (var file in manifest.Files) {
			if (string.Equals(file.Id, key, StringComparison.OrdinalIgnoreCase) ||
				string.Equals(file.FileName, key, StringComparison.OrdinalIgnoreCase)) {
				artifact = file;
				break;
			}
		}

		if (artifact is null || string.IsNullOrEmpty(artifact.FileName) || Path.GetFileName(artifact.FileName) != artifact.FileName) {
			return Results.NotFound();
		}

		string fullPath = Path.Combine(DownloadsDir, artifact.FileName);
		if (!File.Exists(fullPath)) {
			return Results.NotFound();
		}

		if (!string.IsNullOrEmpty(artifact.Sha256)) {
			string etag = $"\"{artifact.Sha256}\"";
			ctx.Response.Headers.ETag = etag;
			ctx.Response.Headers.CacheControl = "no-cache";
			if (Extensions.IsNotModified(ctx, etag)) {
				return Results.StatusCode(StatusCodes.Status304NotModified);
			}
		}

		if (!ContentTypes.TryGetContentType(artifact.FileName, out var contentType)) {
			contentType = "application/octet-stream";
		}

		return Results.File(fullPath, contentType, fileDownloadName: artifact.FileName, enableRangeProcessing: true);
	}
}
