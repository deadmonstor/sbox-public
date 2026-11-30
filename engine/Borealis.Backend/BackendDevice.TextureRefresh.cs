using Borealis.Gpu;
using Borealis.Source2.Materials;
using System.IO;
using System.Threading.Tasks;

namespace Borealis.Backend;

public sealed partial class BackendDevice
{
	sealed class TextureRefresh( BackendTexture target, TextureInfo info )
	{
		public readonly BackendTexture Target = target;
		public readonly TextureInfo Info = info;
		public Task Read;
		public AheadTexture Ready;
		public bool Again;
		public (int, long) Version;
	}

	readonly Dictionary<string, TextureRefresh> textureRefresh = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> negativeTextures = new( StringComparer.OrdinalIgnoreCase );
	(int, long) textureMountVersion;

	internal void QueueTextureRefresh( string path )
	{
		lock ( loadedTextures )
		{
			if ( !loadedTextures.TryGetValue( path, out var known ) || known is not BackendTexture texture || texture.Freeing || !texture.IsValid ) return;
			if ( texture.Stream is { } stream )
			{
				Streamer.Refresh( stream );
				return;
			}

			if ( textureRefresh.TryGetValue( path, out var queued ) && ReferenceEquals( queued.Target, texture ) )
			{
				queued.Again |= queued.Read is not null;
				return;
			}
			// The old job is left in the queue until it releases its own candidate; it cannot refresh a new owner.
			if ( queued is not null ) { queued.Again = true; return; }
			textureRefresh.Add( path, new TextureRefresh( texture, Gpu.InfoOf( texture.Handle ) ) );
		}
	}

	void RefreshCachedTextures()
	{
		lock ( loadedTextures )
		{
			if ( textureRefresh.Count == 0 && negativeTextures.Count == 0 ) return;
			var version = Content.Version;
			if ( textureMountVersion != version )
			{
				textureMountVersion = version;
				foreach ( var path in negativeTextures ) QueueTextureRefresh( path );
			}

			var active = 0;
			foreach ( var refresh in textureRefresh.Values )
				if ( refresh.Read is not null ) active++;
			foreach ( var (path, refresh) in textureRefresh )
			{
				var target = refresh.Target;
				var owned = ReferenceEquals( loadedTextures.GetValueOrDefault( path ), target ) && target.IsValid && !target.Freeing;
				if ( refresh.Read is not { } read )
				{
					if ( !owned ) textureRefresh.Remove( path );
					else if ( active < 2 )
					{
						refresh.Version = version;
						refresh.Read = StartTextureRefresh( path, refresh );
						active++;
					}
					continue;
				}

				if ( !read.IsCompleted ) continue;
				var again = refresh.Again || refresh.Version != version;
				var ahead = refresh.Ready;
				if ( owned && !again && ahead?.File is { } file )
				{
					if ( Gpu.IsReplacing( target.Handle ) || !UploadAhead( path, ahead, file ) ) continue;
					try
					{
						target.Swap( ahead.Image );
						ahead.Image = default;
						negativeTextures.Remove( path );
						Gpu.ReplaceSoon();
					}
					catch
					{
						textureRefresh.Remove( path );
						ReleaseRefreshAhead( ahead );
						throw;
					}
				}

				ReleaseRefreshAhead( ahead );
				refresh.Ready = null;
				refresh.Again = false;
				refresh.Read = null;
				active--;
				if ( !owned || !again ) textureRefresh.Remove( path );
				if ( !owned && again && loadedTextures.GetValueOrDefault( path ) is BackendTexture next && next.IsValid && !next.Freeing )
				{
					// Queue the new owner's request on the following update, without mutating the active enumeration.
					retryTextureRefresh.Add( path );
				}
			}
			foreach ( var path in retryTextureRefresh ) QueueTextureRefresh( path );
			retryTextureRefresh.Clear();
		}
	}

	readonly List<string> retryTextureRefresh = new();

	void ReleaseRefreshAhead( AheadTexture ahead )
	{
		if ( ahead is null ) return;
		CountAhead( ahead, -1 );
		ReleaseAhead( ahead );
	}

	Task StartTextureRefresh( string path, TextureRefresh refresh )
	{
		QueueWorkItem();
		return Read( async () =>
		{
			var admitted = false;
			AheadTexture candidate = null;
			long reserved = 0;
			try
			{
				if ( !(admitted = StartWorkItem( "texture refresh" )) ) return false;
				candidate = new AheadTexture { Whole = true };
				var cost = ReadAheadCost( path, tail: false, candidate );
				if ( cost == 0 || !await ReserveReadAhead( path, cost, refresh: true ).ConfigureAwait( false ) ) return false;
				reserved = cost;
				if ( !ReadTextureInput( path, tail: false, candidate, reserved ) ) return false;
				var file = candidate.File;
				if ( file is null || !CanRefresh( file, refresh.Info ) || !await PrepareTextureRead( path, candidate, TextureStreamer.Bytes( file, 0 ), refresh.Info ).ConfigureAwait( false ) || workItems.IsClosed ) return false;
				lock ( loadedTextures )
				{
					reservedReadAhead -= reserved;
					reserved = 0;
					CountAhead( candidate, 1 );
				}
				refresh.Ready = candidate;
				candidate = null;
				return true;
			}
			catch ( InvalidDataException ) { return false; }
			finally
			{
				ReleaseAhead( candidate );
				lock ( loadedTextures ) reservedReadAhead -= reserved;
				EndWorkItem( admitted );
			}
		} ).Unwrap();
	}

	static bool CanRefresh( TextureFile file, in TextureInfo live )
	{
		var layers = live.Dimension is TextureDimension.TextureCube or TextureDimension.TextureCubeArray ? live.Layers * 6 : live.Layers;
		return file.Format == live.Format && file.Dimension == live.Dimension && file.Width == live.Width && file.Height == live.Height
			&& file.Depth == live.Depth && file.Slices == layers && file.Mips == live.Mips;
	}

	void ReleaseTextureRefreshes()
	{
		foreach ( var refresh in textureRefresh.Values )
			ReleaseRefreshAhead( refresh.Ready );
		textureRefresh.Clear();
		negativeTextures.Clear();
	}
}
