using Sandbox.Network;
using Sandbox.Utility;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Advertises checksums on join and sends whole archives in live updates.
/// </summary>
internal sealed class CodeArchiveTable() : StringTable( "CodeArchive", true )
{
	internal bool UseSha256 { get; set; } = true;

	protected override Entry CreateEntry() => new FileEntry();

	sealed class AdvertisedArchive( CodeArchiveHash checksum ) : FileEntry
	{
		internal readonly CodeArchiveHash Checksum = checksum;
		internal (string Path, byte[] Bytes) Download;
		internal string JoinAssemblyPath;
	}

	CodeArchiveHash ChecksumOf( Entry entry ) => UseSha256
		? new CodeArchiveHash( ((FileEntry)entry).Digest )
		: new CodeArchiveHash( null, Crc64.FromBytes( entry.Data ) );

	protected override void WriteSnapshotEntry( Entry entry, ref ByteStream bs )
	{
		var checksum = ChecksumOf( entry );
		if ( checksum.Sha256 is { } hash ) bs.Write( hash );
		else bs.Write( checksum.LegacyCrc );
	}

	internal override void ReadSnapshot( ByteStream bs )
	{
		Reset();
		while ( bs.Read<string>() is { } name )
		{
			var checksum = UseSha256
				? new CodeArchiveHash( bs.Read<Sha256Digest>() )
				: new CodeArchiveHash( null, bs.Read<ulong>() );
			Entries.Add( name, new AdvertisedArchive( checksum ) { Name = name } );
		}
	}

	internal string GetJoinAssemblyPath( string name, byte[] source )
	{
		return Entries.GetValueOrDefault( name ) is AdvertisedArchive entry && entry.Data == source
			? entry.JoinAssemblyPath : null;
	}

	static string BundledArchivePath( AdvertisedArchive entry )
	{
		if ( entry.Checksum.Sha256 is null || entry.Name != "package.facepunch.sandbox" || !Project.IsRetailGameClient )
			return null;

		if ( Application.GamePackage is not LocalPackage { Project: { } project }
			|| Project.BundledProjectPath( project.ConfigFilePath ) != Project.SandboxProject )
			return null;

		return Path.Combine( project.GetRootPath(), ".bin", "package.facepunch.sandbox.cll" );
	}

	internal async Task<bool> ResolveAsync( Connection host, LoadedAssembly[] loaded, CancellationToken token )
	{
		foreach ( var entry in Entries.Values.OfType<AdvertisedArchive>().ToArray() )
		{
			if ( !IsPending( entry ) ) continue;

			var bytes = loaded.FirstOrDefault( a => a.Name == entry.Name )?.CodeArchiveBytes;
			if ( bytes is null || !entry.Checksum.Matches( bytes ) )
			{
				if ( BundledArchivePath( entry ) is { } bundled )
				{
					var installed = await Task.Run( () =>
					{
						var archive = CompilerOutput.ReadPrecompiledFile( bundled, CodeArchive.MaxUnpackedSize );
						return archive is not null && entry.Checksum.Matches( archive ) ? archive : null;
					}, token );
					token.ThrowIfCancellationRequested();
					if ( !IsPending( entry ) ) continue;
					if ( installed is not null )
					{
						entry.Data = installed;
						entry.JoinAssemblyPath = CompilerOutput.JoinAssemblyPath( bundled );
						continue;
					}
				}

				var path = CodeArchiveCache.GetPath( host, entry.Checksum );
				bytes = path is null ? null : await CodeArchiveCache.ReadAsync( path, entry.Checksum, token );
				token.ThrowIfCancellationRequested();
				if ( !IsPending( entry ) ) continue;

				if ( bytes is null )
				{
					var response = entry.Checksum.Sha256 is { } hash
						? host.SendRequest( new RequestCodeArchiveByHash( entry.Name, hash ), token )
						: host.SendRequest( new RequestCodeArchive( entry.Name, entry.Checksum.LegacyCrc ), token );
					bytes = await response as byte[];
					if ( !IsPending( entry ) ) continue;
					if ( bytes is not { Length: > 0 } || !entry.Checksum.Matches( bytes ) ) return false;
					if ( path is not null ) entry.Download = (path, bytes);
				}
			}

			entry.Data = bytes;
		}

		return true;
	}

	internal void CacheDownloads()
	{
		List<(string Path, byte[] Bytes)> downloads = null;
		foreach ( var value in Entries.Values )
		{
			if ( value is not AdvertisedArchive entry || entry.Download.Bytes is null ) continue;
			if ( entry.Data == entry.Download.Bytes )
				(downloads ??= []).Add( entry.Download );
			entry.Download = default;
		}

		if ( downloads is not null ) CodeArchiveCache.Store( downloads );
	}

	/// <summary>
	/// Reuse sources individually, but only enroll a published package as a complete matching set.
	/// </summary>
	internal bool UseInstalledArchives( IEnumerable<(string Name, byte[] Archive, bool HasAssembly)> installed )
	{
		bool any = false, complete = true;
		foreach ( var (name, archive, hasAssembly) in installed )
		{
			any = true;
			var entry = Entries.GetValueOrDefault( name );
			if ( entry?.Data is { } data )
				complete &= data.AsSpan().SequenceEqual( archive );
			else if ( entry is AdvertisedArchive advertised && advertised.Checksum.Matches( archive ) )
				entry.Data = archive;
			else
				complete = false;

			complete &= hasAssembly;
		}

		return any && complete;
	}

	bool IsPending( Entry entry ) => entry.Data is null && Entries.GetValueOrDefault( entry.Name ) == entry;

	internal void OnRequest( RequestCodeArchiveByHash request, Connection client, Guid id )
		=> Reply( request.Name, new CodeArchiveHash( request.Hash ), client, id );

	internal void OnRequest( RequestCodeArchive request, Connection client, Guid id )
		=> Reply( request.Name, new CodeArchiveHash( null, request.Checksum ), client, id );

	void Reply( string name, CodeArchiveHash checksum, Connection client, Guid id )
	{
		if ( client.System?.IsHost != true || client.State != Connection.ChannelState.Welcome ) return;

		var entry = name is null ? null : Entries.GetValueOrDefault( name );
		var bytes = entry?.Data;
		if ( bytes is null || ChecksumOf( entry ) != checksum )
		{
			// Deliver the newer version (or its removal) before answering the old request.
			client.System.SendTableUpdates();
			bytes = [];
		}

		client.SendResponse( id, bytes );
	}
}
