using Sandbox.Network;
using System.IO;
using System.Threading;
using static Sandbox.NetworkAssetBlocks;

namespace Sandbox;

internal partial class LargeNetworkFiles
{
	async Task DownloadBlocks( DownloadPlan plan, Join owner )
	{
		foreach ( var patch in plan.Patches.Values )
		{
			// Avoid a second scan and round trip for small patches and already cached joins.
			long pending = 0;
			foreach ( var download in plan.Pending.Values )
			{
				if ( !download.Targets.Any( x => x.Patch == patch ) ) continue;
				pending += download.Info.Size;
				if ( pending >= 256 * 1024 ) break;
			}
			if ( pending < 256 * 1024 || !CanIndex( patch.Host ) ) continue;

			var mount = patch.Mount;
			var installed = await mount.GetIndex();
			owner.Check();
			if ( installed.Files.Count == 0 || !CanIndex( installed ) ) continue;

			LoadingScreen.Title = "Checking network files";
			var token = owner.Token;
			var request = new RequestAssetBlocks( mount.Key, patch.Version, [] );
			var reply = await owner.Host.SendRequest( request, token );
			owner.Check();
			if ( reply is not byte[] { Length: > 0 and <= MaxBlocks * EntrySize } bytes || bytes.Length % EntrySize != 0 ) continue;

			// Only the requests need the game thread, not a round trip through it for every small file.
			var network = TaskScheduler.FromCurrentSynchronizationContext();
			var reader = await mount.RunRead( async cancellation =>
			{
				var batch = BlockReader.Create( patch, installed, bytes, plan, cancellation );
				if ( batch is not null ) await batch.Store( owner, network, cancellation );
				return batch;
			}, token );
			owner.Check();
			if ( reader is null ) continue;

			foreach ( var (item, path) in reader.Completed )
			{
				InstallDownload( item, path, owner );
				plan.Pending.Remove( item.Info );
			}
			Log.Info( $"Network asset blocks: {reader.Completed.Count}/{reader.Files.Count} files, {reader.Received} bytes requested, {bytes.Length} index bytes" );
		}
	}

	sealed class BlockReader( Patch patch )
	{
		internal readonly List<Download> Files = new();
		internal readonly List<(Download Item, string Path)> Completed = new();
		readonly List<Location> pieces = new();
		internal long Received { get; private set; }

		// The host index has no filenames. Each file must end on a block boundary at its advertised size.
		internal static BlockReader Create( Patch patch, NetworkAssetManifest installed, byte[] bytes, DownloadPlan plan, CancellationToken token )
		{
			Dictionary<Sha256Digest, Location> local;
			try
			{
				local = Lookup( installed, patch.Mount.Source.Redirect, token );
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { return null; }
			if ( local is null ) return null;

			var result = new BlockReader( patch );
			var selected = new HashSet<LargeFileInfo>();
			using var input = ByteStream.CreateReader( bytes );
			int index = 0;
			foreach ( var (name, info) in patch.Host.Files )
			{
				token.ThrowIfCancellationRequested();
				var needed = plan.Pending.TryGetValue( info, out var item ) && info.Size > 0
					&& item.Targets.Any( x => x.Patch == patch && x.Name == name ) && selected.Add( info );
				if ( needed ) result.Files.Add( item );
				long remaining = info.Size;
				while ( remaining > 0 )
				{
					if ( !input.TryRead( out int length ) || length is <= 0 or > MaxLength || length > remaining
						|| (length < MinLength && length != remaining) || !input.TryRead( out Sha256Digest hash ) ) return null;
					if ( needed )
					{
						result.pieces.Add( local.TryGetValue( hash, out var block ) && block.Length == length
							? block : new( null, index, length ) );
					}
					remaining -= length;
					index++;
				}
			}
			return input.ReadRemaining == 0 ? result : null;
		}

		internal async Task Store( Join owner, TaskScheduler network, CancellationToken token )
		{
			async Task<byte[]> Fetch( int[] indices )
			{
				owner.Check();
				LoadingScreen.Title = $"Downloading Files ({Completed.Count}/{Files.Count})";
				var request = new RequestAssetBlocks( patch.Mount.Key, patch.Version, indices );
				return await owner.Host.SendRequest( request, token ) as byte[];
			}

			Task<byte[]> Request( int[] indices ) =>
				Task.Factory.StartNew( () => Fetch( indices ), token, TaskCreationOptions.DenyChildAttach, network ).Unwrap();

			foreach ( var item in Files )
			{
				token.ThrowIfCancellationRequested();
				var path = await owner.Cache.Store( item.Info, offset => Read( item.Info.Size - offset, Request ), token );
				// A local file can change after indexing. Leave unfinished files in the normal download queue.
				if ( path is null ) return;
				Completed.Add( (item, path) );
			}
		}

		int next, ready, consumed;
		byte[] response;

		// One bounded reply spans file boundaries. The cache still writes and verifies one file at a time.
		async Task<byte[]> Read( long remaining, Func<int[], Task<byte[]>> request )
		{
			if ( next == ready )
			{
				var indices = new List<int>();
				int size = 0;
				while ( ready < pieces.Count )
				{
					var piece = pieces[ready];
					if ( piece.Path is null )
					{
						if ( size + piece.Length > BatchBytes || indices.Count == MaxBatch ) break;
						indices.Add( (int)piece.Offset );
						size += piece.Length;
					}
					ready++;
				}
				if ( size > 0 )
				{
					response = await request( indices.ToArray() );
					if ( response?.Length != size ) return null;
					Received += size;
					consumed = 0;
				}
			}

			int start = next, length = 0;
			while ( next < ready && length + pieces[next].Length <= Math.Min( remaining, BatchBytes ) )
				length += pieces[next++].Length;

			try
			{
				return Assemble( start, length );
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { return null; }
		}

		byte[] Assemble( int start, int length )
		{
			var result = new byte[length];
			using var reader = new Reader();
			int offset = 0;
			for ( int i = start; i < next; i++ )
			{
				var piece = pieces[i];
				var target = result.AsSpan( offset, piece.Length );
				if ( piece.Path is null )
				{
					response.AsSpan( consumed, piece.Length ).CopyTo( target );
					consumed += piece.Length;
				}
				else reader.Copy( piece, target );
				offset += piece.Length;
			}
			return result;
		}
	}
}
