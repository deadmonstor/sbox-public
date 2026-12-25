using Sandbox.Network;
using Sandbox.Utility;
using System;
using System.Collections.Generic;
using System.IO;

namespace Sandbox;

internal readonly record struct CodeArchiveHash( Sha256Digest? Sha256, ulong LegacyCrc = 0 )
{
	internal bool Matches( byte[] data ) => Sha256 is { } digest
		? Sha256Digest.Of( data ) == digest
		: Crc64.FromBytes( data ) == LegacyCrc;

	public override string ToString() => Sha256?.ToString() ?? LegacyCrc.ToString( "X16" );
}

internal static class CodeArchiveCache
{
	const int MaxBytes = 128 * 1024 * 1024;
	const int MaxFiles = 256;

	internal static string GetPath( Connection host, CodeArchiveHash checksum )
	{
		if ( AssetDownloadCache.HostFolder is not { } root || HostAssetCache.ServerKey( host ) is not { } key )
			return null;

		return Path.Combine( root, "archives", $"{key}-{checksum}.bin" );
	}

	internal static Task<byte[]> ReadAsync( string path, CodeArchiveHash checksum, CancellationToken token ) => Task.Run( () =>
	{
		try
		{
			if ( !File.Exists( path ) ) return null;
			byte[] bytes;
			using ( var file = File.OpenRead( path ) )
			{
				if ( file.Length is <= 0 or > CodeArchive.MaxUnpackedSize ) return null;
				bytes = GC.AllocateUninitializedArray<byte>( (int)file.Length );
				file.ReadExactly( bytes );
			}

			token.ThrowIfCancellationRequested();
			if ( !checksum.Matches( bytes ) ) return null;

			try { File.SetLastWriteTimeUtc( path, DateTime.UtcNow ); }
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }
			return bytes;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { return null; }
	}, token );

	internal static void Store( List<(string Path, byte[] Bytes)> downloads )
	{
		_ = Task.Run( () =>
		{
			try
			{
				var folder = Directory.CreateDirectory( Path.GetDirectoryName( downloads[0].Path ) );
				foreach ( var (path, bytes) in downloads )
				{
					if ( bytes.Length > CodeArchive.MaxUnpackedSize ) continue;
					var temp = path + "." + Guid.NewGuid().ToString( "N" );
					try
					{
						File.WriteAllBytes( temp, bytes );
						File.Move( temp, path, overwrite: true );
					}
					finally
					{
						File.Delete( temp );
					}
				}

				long size = 0;
				int count = 0;
				foreach ( var file in folder.EnumerateFiles( "*.bin*" ).OrderByDescending( f => f.LastWriteTimeUtc ) )
				{
					if ( file.Extension != ".bin" )
					{
						if ( file.LastWriteTimeUtc < DateTime.UtcNow.AddDays( -1 ) ) file.Delete();
						continue;
					}

					size += file.Length;
					if ( ++count > MaxFiles || size > MaxBytes ) file.Delete();
				}
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				Log.Trace( $"Couldn't cache code archives: {e.Message}" );
			}
		} );
	}
}
