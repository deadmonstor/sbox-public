using Borealis.Backend;
using Borealis.Gpu;
using Sandbox;

namespace BorealisGpuTests;

[TestClass]
public class SkinnedShadowPacketTests
{
	[TestMethod]
	public void WritesWorldBoxesInInstanceOrderAndKeepsMissingBoxes()
	{
		using var transforms = new TransformBuffer();
		transforms.Clear();
		var far = transforms.Add( Matrix.Identity, Color.White );
		var near = transforms.Add( Matrix.Identity, Color.White );
		var unknown = transforms.Add( Matrix.Identity, Color.White );
		transforms.SetSkinBounds( far, new Vector3( 900, -20, 60 ), new Vector3( 6, 10, 12 ) );
		transforms.SetSkinBounds( near, new Vector3( 4, 7, 10 ), new Vector3( 2, 3, 5 ) );
		transforms.AddInstance( far ); // Different draw, not part of the packet.
		var first = transforms.AddInstance( near );
		transforms.AddInstance( unknown );
		transforms.AddInstance( far );

		var packet = new uint[24];
		Assert.AreEqual( 24, BackendContext.PackSkinnedShadowBoxes( packet, transforms, first, 3 ) );
		CollectionAssert.AreEqual( Box( 4, 7, 10, 2, 3, 5 ), packet[..8] );
		CollectionAssert.AreEqual( new uint[] { 0, 0, 0, 1, 0, 0, 0, 1 }, packet[8..16] );
		CollectionAssert.AreEqual( Box( 900, -20, 60, 6, 10, 12 ), packet[16..] );

		transforms.Clear();
		var reused = transforms.Add( Matrix.Identity, Color.White );
		Assert.AreEqual( far, reused );
		first = transforms.AddInstance( reused );
		Assert.AreEqual( 8, BackendContext.PackSkinnedShadowBoxes( packet, transforms, first, 1 ) );
		CollectionAssert.AreEqual( new uint[] { 0, 0, 0, 1, 0, 0, 0, 1 }, packet[..8], "the old generation's box cannot reject this instance" );
		transforms.SetSkinBounds( reused, new Vector3( 700, 80, 50 ), new Vector3( 9, 10, 20 ) );
		BackendContext.PackSkinnedShadowBoxes( packet, transforms, first, 1 );
		CollectionAssert.AreEqual( Box( 700, 80, 50, 9, 10, 20 ), packet[..8] );
	}

	static uint[] Box( float x, float y, float z, float dx, float dy, float dz )
		=> [BitConverter.SingleToUInt32Bits( x ), BitConverter.SingleToUInt32Bits( y ), BitConverter.SingleToUInt32Bits( z ), 1,
			BitConverter.SingleToUInt32Bits( dx ), BitConverter.SingleToUInt32Bits( dy ), BitConverter.SingleToUInt32Bits( dz ), 0];
}
