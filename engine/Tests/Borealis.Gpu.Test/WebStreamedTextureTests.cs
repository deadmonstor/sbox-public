using Borealis.Backend;
using Borealis.Source2;
using Borealis.Source2.Materials;
using Borealis.Source2.Resources;
using System.Buffers.Binary;
using System.IO;

namespace BorealisGpuTests;

/// <summary>
/// Web-streamed textures: a game package's texture on disk is the start of its file (its smaller mips), and the engine
/// keeps the start of the whole file it has downloaded so far beside it, as <c>.resident</c>.
/// </summary>
[TestClass]
public class WebStreamedTextureTests
{
	/// <summary>A core texture with three or more mips stored as blocks (not a PNG), whole.</summary>
	static byte[] CoreTexture()
	{
		var root = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( root is null ) Missing.Content( "No game content" );

		foreach ( var file in Directory.EnumerateFiles( Path.Combine( root, "materials" ), "*.vtex_c", SearchOption.AllDirectories ).Order( StringComparer.Ordinal ) )
		{
			if ( new FileInfo( file ).Length < 64 << 10 ) continue;
			var bytes = File.ReadAllBytes( file );
			var texture = TextureFile.Read( bytes );
			if ( texture.Mips >= 3 && texture.Format != Borealis.Gpu.Format.Unknown && texture.Format != Borealis.Gpu.Format.RGBA8Unorm ) return bytes;
		}

		Missing.Content( "No block-compressed texture in the core content" );
		return null;
	}

	/// <summary>
	/// A file that ends part way through its finer mips reads as the mips it holds whole, the same as the whole file's; one
	/// that doesn't hold even its last mip still throws.
	/// </summary>
	[TestMethod]
	public void TruncatedFileReadsTheMipsItHolds()
	{
		var whole = CoreTexture();
		var full = TextureFile.Read( whole );

		// Mips from 1 down, and part of mip 0, as a prefetch cut short leaves it
		var from1 = (int)TextureFile.PrefixNeeded( whole, 1 );
		var cut = whole.AsSpan( 0, from1 + 100 ).ToArray();
		var read = TextureFile.Read( cut );

		Assert.AreEqual( 1, read.TopMip );
		Assert.AreEqual( full.Mips, read.Mips );
		Assert.IsNull( read.MipData[0] );
		for ( int mip = 1; mip < full.Mips; mip++ ) CollectionAssert.AreEqual( full.Mip( mip ).ToArray(), read.Mip( mip ).ToArray(), $"mip {mip}" );

		var tooShort = whole.AsSpan( 0, (int)TextureFile.PrefixNeeded( whole, full.Mips - 1 ) - 1 ).ToArray();
		Assert.ThrowsException<InvalidDataException>( () => TextureFile.Read( tooShort ) );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void StoredMipUpgradesReuseOnlyAnUnchangedSource( bool packaged )
	{
		const string logical = "texture.vtex";
		const string compiled = logical + "_c";
		var folder = Directory.CreateTempSubdirectory();
		var loose = Path.Combine( folder.FullName, compiled );
		var resident = loose + ".resident";
		var content = new ContentFiles();
		IDisposable mount = null;
		TextureFile tail = null, first = null, second = null, restarted = null;
		try
		{
			VpkFile OpenArchive( byte value )
			{
				var archive = Path.Combine( folder.FullName, $"{value}.vpk" );
				// Mip 1 spans the boundary between directory preload and inline archive bytes.
				File.WriteAllBytes( archive, VpkFileTests.Write( [(compiled, CompressedTexture( value ), 113)] ) );
				return VpkFile.Open( archive );
			}
			using var firstArchive = packaged ? OpenArchive( 17 ) : null;
			using var replacementArchive = packaged ? OpenArchive( 31 ) : null;

			void Publish( byte value )
			{
				var bytes = packaged ? null : CompressedTexture( value );
				if ( packaged )
				{
					mount?.Dispose();
					mount = content.MountPackage( value == 17 ? firstArchive : replacementArchive );
				}
				else if ( !File.Exists( resident ) )
				{
					File.WriteAllBytes( loose, bytes.AsSpan( 0, 109 ).ToArray() );
					File.WriteAllBytes( resident, bytes );
				}
				else
				{
					var next = resident + ".tmp";
					File.WriteAllBytes( next, bytes );
					File.SetLastWriteTimeUtc( next, File.GetLastWriteTimeUtc( resident ) );
					File.Move( next, resident, overwrite: true );
				}
			}

			if ( !packaged ) content.Resolve = _ => loose;
			Publish( 17 );
			tail = TextureStreamer.ReadMips( content, logical, 2 );
			Assert.IsNotNull( tail );
			if ( tail.StoredState.Layout is null ) Assert.Inconclusive( "The filesystem does not provide a stable read revision." );

			TextureFile Upgrade( int top, TextureFile previous )
			{
				string found = null;
				return TextureStreamer.ReadMips( content, logical, top, ref found, out _, previous.TopMip,
					previous.ContentHash( previous.TopMip ), previous.StoredState );
			}

			first = Upgrade( 1, tail );
			Assert.IsNotNull( first );
			Assert.AreEqual( 2, first.StoredEndMip );
			Assert.IsNull( first.MipData[2] );
			Assert.AreEqual( 16L, first.DecodedBytes );
			Assert.AreEqual( tail.ContentHash( 2 ), first.ContentHash( 2 ) );

			second = Upgrade( 0, first );
			Assert.IsNotNull( second );
			Assert.AreEqual( 1, second.StoredEndMip );
			Assert.IsNull( second.MipData[1] );
			Assert.IsNull( second.MipData[2] );
			Assert.AreEqual( 64L, second.DecodedBytes );
			Assert.AreEqual( first.ContentHash( 1 ), second.ContentHash( 1 ) );

			Publish( 31 );
			restarted = Upgrade( 0, first );
			Assert.IsNotNull( restarted );
			Assert.IsTrue( restarted.StoredEndMip >= restarted.Mips, "a changed source reads the old mip range too" );
			Assert.AreNotEqual( first.ContentHash( 1 ), restarted.ContentHash( 1 ) );
			Assert.AreEqual( (byte)31, restarted.Mip( 2 )[0] );
		}
		finally
		{
			restarted?.Release();
			second?.Release();
			first?.Release();
			tail?.Release();
			mount?.Dispose();
			folder.Delete( recursive: true );
		}
	}

	static byte[] CompressedTexture( byte value )
	{
		const int data = 28, metadataEnd = 104;
		var bytes = new byte[metadataEnd + 5 + 9 + 10];
		void Int( int at, int n ) => BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( at ), n );
		void Short( int at, ushort n ) => BinaryPrimitives.WriteUInt16LittleEndian( bytes.AsSpan( at ), n );

		Int( 0, metadataEnd );
		Short( 4, 12 ); // Resource header version.
		Int( 8, 8 ); Int( 12, 1 );
		"DATA"u8.CopyTo( bytes.AsSpan( 16 ) );
		Int( 20, 8 ); Int( 24, metadataEnd - data );
		Short( data, 1 ); Short( data + 20, 8 ); Short( data + 22, 8 );
		bytes[data + 26] = 3; // R8.
		bytes[data + 27] = 3;
		Int( data + 32, 8 ); Int( data + 36, 1 );
		Int( data + 40, 4 ); Int( data + 44, 8 ); Int( data + 48, 12 ); // Stored-size record.
		Int( data + 52, 1 ); Int( data + 56, 8 ); Int( data + 60, 3 ); // LZ4, relative array, mip count.
		Int( data + 64, 10 ); Int( data + 68, 9 ); Int( data + 72, 5 );
		ReadOnlySpan<byte> stored =
		[
			0x40, value, value, value, value,
			0x17, value, 1, 0, 0x40, value, value, value, value,
			0x1f, value, 1, 0, 40, 0x40, value, value, value, value,
		];
		stored.CopyTo( bytes.AsSpan( metadataEnd ) );
		return bytes;
	}

	/// <summary>A resolved texture's <c>.resident</c> is read in its place when it holds more of the file, and only then.</summary>
	[TestMethod]
	public void FindTakesTheResidentWhenItHoldsMore()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-webstream-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		try
		{
			var longer = Path.Combine( folder, "aaaa.vtex_c" );
			File.WriteAllBytes( longer, new byte[10] );
			File.WriteAllBytes( longer + ".resident", new byte[20] );
			var shorter = Path.Combine( folder, "bbbb.vtex_c" );
			File.WriteAllBytes( shorter, new byte[10] );
			File.WriteAllBytes( shorter + ".resident", new byte[10] );
			var alone = Path.Combine( folder, "cccc.vtex_c" );
			File.WriteAllBytes( alone, new byte[10] );
			var model = Path.Combine( folder, "dddd.vmdl_c" );
			File.WriteAllBytes( model, new byte[10] );
			File.WriteAllBytes( model + ".resident", new byte[20] );

			var files = new ContentFiles
			{
				Resolve = path => path switch
				{
					"materials/longer.vtex_c" => longer,
					"materials/shorter.vtex_c" => shorter,
					"materials/alone.vtex_c" => alone,
					"models/model.vmdl_c" => model,
					_ => null,
				},
			};

			Assert.AreEqual( longer + ".resident", files.Find( "materials/longer.vtex" ) );
			Assert.AreEqual( 20, files.TryRead( "materials/longer.vtex" ).Length );
			Assert.AreEqual( 20, files.TryReadPrefix( "materials/longer.vtex", long.MaxValue ).Length );
			Assert.AreEqual( shorter, files.Find( "materials/shorter.vtex" ), "no more than the prefix" );
			Assert.AreEqual( alone, files.Find( "materials/alone.vtex" ) );
			Assert.AreEqual( model, files.Find( "models/model.vmdl" ), "only textures stream" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
