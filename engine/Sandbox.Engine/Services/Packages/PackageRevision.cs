using Sandbox.Services;
using System.Threading;

namespace Sandbox;

internal sealed class PackageRevision : Package.IRevision
{
	long Package.IRevision.VersionId => AssetVersionId;
	long Package.IRevision.FileCount => FileCount;
	long Package.IRevision.TotalSize => TotalSize;
	DateTimeOffset Package.IRevision.Created => Created;
	int Package.IRevision.EngineVersion => EngineVersion;
	ManifestSchema Package.IRevision.Manifest => _manifest;

	public long FileCount { get; set; }
	public long AssetVersionId { get; set; }
	public long TotalSize { get; set; }
	public string ManifestUrl { get; set; }
	public string Summary { get; set; }
	public DateTimeOffset Created { get; set; }
	public int EngineVersion { get; set; }
	public string Meta { get; set; }
	public string Changes { get; set; }

	ManifestSchema _manifest;
	Task _manifestDownload;

	string ManifestCacheKey => $"manifest.{AssetVersionId}";

	/// <summary>
	/// The manifest might not be immediately available until you've downloaded it. Callers that
	/// overlap, like a prefetch and the install it runs ahead of, share the one download. A download
	/// that fails leaves no manifest, so the next caller tries again instead of installing nothing.
	/// </summary>
	public Task DownloadManifestAsync( CancellationToken token )
	{
		if ( _manifest != null )
			return Task.CompletedTask;

		if ( token.IsCancellationRequested ) return Task.FromCanceled( token );
		return (_manifestDownload ??= DownloadManifestInternalAsync()).WaitAsync( token );
	}

	ManifestSchema ReadCachedManifest()
	{
		if ( !ServiceCache.TryReadDisk<ManifestSchema>( ManifestCacheKey, out var cached )
			|| cached.Files is not { } files || files.LongLength != FileCount )
			return null;

		foreach ( ref readonly var file in files.AsSpan() )
		{
			if ( string.IsNullOrEmpty( file.Path ) || string.IsNullOrEmpty( file.Url ) || file.Size < 0
				|| !ulong.TryParse( file.Crc, System.Globalization.NumberStyles.HexNumber, null, out _ ) )
				return null;
		}

		return cached;
	}

	async Task DownloadManifestInternalAsync()
	{
		if ( string.IsNullOrEmpty( ManifestUrl ) )
		{
			_manifest = new ManifestSchema();
			return;
		}

		try
		{
			// Published revision IDs are immutable. Never reuse a manifest for an unversioned package.
			if ( AssetVersionId > 0 )
			{
				_manifest = await Task.Run( ReadCachedManifest );
				if ( _manifest is not null ) return;
			}

			var manifest = await Utility.Web.DownloadJson<ManifestSchema>( ManifestUrl );
			if ( manifest is not null && AssetVersionId > 0 )
				await ServiceCache.WriteDiskAsync( ManifestCacheKey, manifest );

			_manifest = manifest;
		}
		catch ( System.Exception e )
		{
			Log.Warning( e, $"Manifest: Couldn't load manifest ({e.Message})" );
		}
		finally
		{
			_manifestDownload = null;
		}
	}

	internal static PackageRevision FromDto( Sandbox.Services.PackageVersion x )
	{
		return new PackageRevision
		{
			FileCount = x.FileCount,
			AssetVersionId = x.AssetVersionId,
			TotalSize = x.TotalSize,
			ManifestUrl = x.ManifestUrl,
			Created = x.Created,
			Summary = x.Changes,
			EngineVersion = x.EngineVersion,
			Meta = x.Meta,
			Changes = x.Changes,
		};
	}
}
