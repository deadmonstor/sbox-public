using Borealis.Source2.Compression;
using System.IO;
using System.Threading;

namespace BorealisGpuTests;

/// <summary>Zstandard decoding's scratch is kept between decodes, whichever thread decodes.</summary>
[TestClass]
[DoNotParallelize]
public class ZstdTests
{
	/// <summary>One frame holding <paramref name="data"/> as a raw block, its size in the header.</summary>
	static byte[] RawFrame( byte[] data )
	{
		var block = 1 | (data.Length << 3);
		return [0x28, 0xB5, 0x2F, 0xFD, 0x20, (byte)data.Length, (byte)block, (byte)(block >> 8), (byte)(block >> 16), .. data];
	}

	[TestMethod]
	public void ARawFrameDecodes()
	{
		var frame = RawFrame( [1, 2, 3, 4, 5] );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3, 4, 5 }, Zstd.Decompress( frame, 5 ) );
	}

	[TestMethod]
	public void AllocationAcceptsConcatenatedFramesWithSkipsAndADictionary()
	{
		byte[] source =
		[
			.. RawFrame( [1, 2] ),
			0x5F, 0x2A, 0x4D, 0x18, 2, 0, 0, 0, 0xAA, 0xBB,
			0x28, 0xB5, 0x2F, 0xFD, 0, 0, // No advertised content size.
			0x3C, 0, 0, 0, 1, 0x54, 0, 0, 0, 1, // A compressed block matching three bytes from dictionary history.
			0x13, 0, 0, 6, // A final RLE block of two bytes.
			0x28, 0xB5, 0x2F, 0xFD, 0x24, 0, 1, 0, 0, 0x99, 0xE9, 0xD8, 0x51, // Empty frame with checksum.
			0x50, 0x2A, 0x4D, 0x18, 0, 0, 0, 0,
		];
		var dictionary = ZstdDictionary.Read( [3, 4, 5, 7] );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3, 4, 5, 6, 6 }, Zstd.Decompress( source, 7, dictionary ) );
	}

	[TestMethod]
	public void AllocationRejectsInvalidExtentsAndSizesBeforeReservingOutput()
	{
		const int size = 128 * 1024;
		byte[] segment = [0x28, 0xB5, 0x2F, 0xFD, 0xA0, 0, 0, 2, 0];
		byte[] noSize = [0x28, 0xB5, 0x2F, 0xFD, 0, 0x38];
		byte[] halfSize = [0x28, 0xB5, 0x2F, 0xFD, 0x80, 0x38, 0, 0, 1, 0];
		(string Name, byte[] Source)[] invalid =
		[
			("total advertised size is too small", RawFrame( [1, 2, 3] )),
			("raw payload is truncated", [.. segment, 1, 0, 0x10, 1]),
			("RLE byte is missing", [.. segment, 3, 0, 0x10]),
			("compressed payload is truncated", [.. segment, 0x25, 0, 0, 0, 0]),
			("compressed block is too short to encode both sections", [.. segment, 0x0D, 0, 0, 0]),
			("compressed output is bounded by the frame window", [0x28, 0xB5, 0x2F, 0xFD, 0, 0, 0x15, 0, 0, 0, 0]),
			("RLE length is exact even without frame content size", [.. noSize, 0x23, 0, 0, 1]),
			("advertised frame sizes are checked individually", [.. halfSize, 3, 0, 4, 1, .. halfSize, 3, 0, 12, 2]),
			("skippable length is truncated", [0x50, 0x2A, 0x4D, 0x18, 1]),
			("skippable payload is truncated", [0x50, 0x2A, 0x4D, 0x18, 8, 0, 0, 0, 0]),
			("skippable payload cannot produce output", [0x50, 0x2A, 0x4D, 0x18, 1, 0, 0, 0, 0]),
			("trailing frame header is truncated", [.. segment, 3, 0, 0x10, 1, 0x28, 0xB5, 0x2F, 0xFD]),
			("checksum is truncated", [0x28, 0xB5, 0x2F, 0xFD, 0xA4, 0, 0, 2, 0, 3, 0, 0x10, 1, 0]),
		];

		foreach ( var (name, source) in invalid )
		{
			var rejected = false;
			var before = GC.GetAllocatedBytesForCurrentThread();
			try
			{
				Zstd.Decompress( source, size );
			}
			catch ( InvalidDataException )
			{
				rejected = true;
			}
			var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
			Assert.IsTrue( rejected, name );
			Assert.IsTrue( allocated < size, $"{name}: allocated {allocated} bytes" );
		}
	}

	/// <summary>
	/// A thread that hasn't decoded before (the thread pool's workers that stream textures come and go) takes a kept scratch
	/// rather than making its own.
	/// </summary>
	[TestMethod]
	public void ANewThreadsDecodeAllocatesNothing()
	{
		var frame = RawFrame( [1, 2, 3, 4, 5, 6, 7, 8] );
		var output = new byte[8];
		Zstd.Decompress( frame, output );

		long allocated = -1;
		var thread = new Thread( () =>
		{
			Zstd.Decompress( frame, output );
			var before = GC.GetAllocatedBytesForCurrentThread();
			Zstd.Decompress( frame, output );
			allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		} );

		// The first decode on the thread is measured too: it mustn't make a scratch of its own
		long first = -1;
		var fresh = new Thread( () =>
		{
			var before = GC.GetAllocatedBytesForCurrentThread();
			Zstd.Decompress( frame, output );
			first = GC.GetAllocatedBytesForCurrentThread() - before;
		} );

		thread.Start();
		thread.Join();
		fresh.Start();
		fresh.Join();
		Assert.AreEqual( 0, allocated, "a thread's second decode" );
		Assert.AreEqual( 0, first, "a new thread's first decode" );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, output );
	}
}
