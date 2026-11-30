using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Source2.Shaders;
using System.Runtime.InteropServices;

namespace BorealisGpuTests;

/// <summary>
/// <see cref="AutoExposure"/>: native's tonemap system ported, counting a frame's luminance per bucket by drawing
/// <c>tonemap_query</c> inside an occlusion query, one bucket a frame. Inconclusive where the shaders aren't built.
/// </summary>
[TestClass]
public class AutoExposureTests : GpuTest
{
	const int Size = 64;

	/// <summary>
	/// A frame whose left half has luminance 0.5 and right half 0.8: the middle 90% lands in two buckets.
	/// The compute path obtains a complete, sampled histogram from one frame; the raster parity path counts a bucket
	/// a frame and reads it three frames later. Both log and classic luminance are exercised.
	/// </summary>
	[TestMethod]
	[DataRow( true, false )]
	[DataRow( false, false )]
	[DataRow( true, true )]
	[DataRow( false, true )]
	public void BucketsCountPixelsInRange( bool logLuminance, bool compute )
	{
		// The Slang module, as the game draws it
		using var backend = new BackendDevice( Device );
		var drawer = new ShaderDrawer( backend );
		var exposure = new AutoExposure( Device, logLuminance );
		try
		{
			var path = compute ? "shaders/borealis_exposure_histogram_cs.shader" : "shaders/tonemap_query.shader";
			var shader = backend.Shaders.Load( path );
			if ( shader is null ) Missing.Content( $"{path} isn't built" );

			var pixels = new Half[Size * Size * 4];
			for ( int y = 0; y < Size; y++ )
			{
				for ( int x = 0; x < Size; x++ )
				{
					var v = (Half)(x < Size / 2 ? 0.5f : 0.8f);
					pixels.AsSpan( (y * Size + x) * 4, 4 ).Fill( v );
				}
			}

			var color = Device.CreateTexture( TextureInfo.Texture2D( Size, Size, Format.RGBA16Float, name: "Frame" ) );
			var upload = Device.BeginCommandList( QueueType.Graphics, "Frame" );
			upload.Barrier( TextureBarrier.Transition( color, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.None, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
			upload.UpdateTexture( color, MemoryMarshal.AsBytes( pixels.AsSpan() ), 0, 0, Size, Size );
			Device.Wait( Device.Submit( upload ) );

			TextureHandle target = default;
			var context = new GraphicsContext( Device, drawer, null );
			context.Track( color, ImageLayout.CopyDestination );

			for ( int frame = 0; frame < (compute ? 1 : exposure.Buckets + 4); frame++ )
			{
				exposure.FrameUpdate( 0 );
				var list = Device.BeginCommandList( QueueType.Graphics, "Count" );
				context.Begin( list );
				if ( !target.IsValid ) target = context.CreateTarget( Size, Size, Format.RGBA8Unorm, name: "Target" );
				context.SetTarget( target );
				if ( compute ) Assert.IsTrue( exposure.DrawHistogram( context, shader, color, 0, 0, Size, Size ) );
				else exposure.Draw( context, shader, color, 0, 0, Size, Size );
				context.Finish();
				Device.Wait( Device.Submit( list ) );
			}

			exposure.FrameUpdate( 0 );

			var counts = Enumerable.Range( 0, exposure.Buckets ).Select( i => exposure.BucketAt( i ) ).ToArray();
			var holding = ( int bucket, float luminance ) =>
			{
				var value = logLuminance ? MathF.Log2( luminance ) : luminance;
				return counts[bucket].Min <= value && value <= counts[bucket].Max;
			};
			var darkPixels = compute ? 7 * 15 : 29 * 57;
			var brightPixels = compute ? 7 * 15 : 28 * 57;
			for ( int i = 0; i < counts.Length; i++ )
			{
				var expected = holding( i, 0.5f ) ? darkPixels : holding( i, 0.8f ) ? brightPixels : 0;
				Assert.AreEqual( expected, counts[i].Pixels, $"bucket {i} ({counts[i].Min}..{counts[i].Max})" );
			}

			exposure.FrameUpdate( 0 );
			Assert.AreNotEqual( 1.0f, exposure.Target, "the histogram moves the target" );
			Assert.IsTrue( float.IsFinite( exposure.Scale ) );
			if ( compute )
			{
				Assert.IsFalse( exposure.DrawHistogram( context, null, color, 0, 0, Size, Size ), "a missing compute variant must restore raster fallback after a prior success" );
				Assert.AreEqual( -1, exposure.BucketAt( 0 ).Pixels, "old compute counts must not mix with raster counts" );
				if ( Device.Capabilities.PreciseOcclusion ) Assert.IsTrue( exposure.Reserve() >= 0, "precise raster metering may resume" );
			}
			context.Release();
			Device.Destroy( color );
		}
		finally
		{
			Device.WaitIdle();
			exposure.Dispose();
			drawer.Dispose();
		}
	}

	/// <summary>
	/// A multisampled frame's resolved colour is metered as native's query meters the multisampled colour, whose
	/// <c>Texture2DMS&lt; float &gt;</c> reads only red: a frame of red 0.8 and green and blue 0.2 (luminance 0.33) counts
	/// every pixel in the bucket holding 0.8, and a single-sampled one in the bucket holding its luminance. Native's query
	/// counts every sample of its multisampled target, so a 4x frame's pixels count four times each.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void MultisampledFramesMeterRed( bool multisampled )
	{
		// The Slang module, as the game draws it: its .shader_c is only Source 2's renderer's
		using var backend = new BackendDevice( Device );
		var errors = new List<string>();
		backend.Passes.Error = e => errors.Add( e );
		using var drawer = new ShaderDrawer( backend );
		var exposure = new AutoExposure( Device );
		try
		{
			var shader = backend.Shaders.Load( "shaders/tonemap_query.shader" );
			if ( shader is null ) Missing.Content( "tonemap_query isn't built" );

			var pixels = new Half[Size * Size * 4];
			for ( int i = 0; i < Size * Size; i++ )
			{
				pixels[i * 4] = (Half)0.8f;
				pixels[i * 4 + 1] = (Half)0.2f;
				pixels[i * 4 + 2] = (Half)0.2f;
				pixels[i * 4 + 3] = (Half)1.0f;
			}

			var color = Device.CreateTexture( TextureInfo.Texture2D( Size, Size, Format.RGBA16Float, name: "Frame" ) );
			var upload = Device.BeginCommandList( QueueType.Graphics, "Frame" );
			upload.Barrier( TextureBarrier.Transition( color, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.None, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
			upload.UpdateTexture( color, MemoryMarshal.AsBytes( pixels.AsSpan() ), 0, 0, Size, Size );
			Device.Wait( Device.Submit( upload ) );

			TextureHandle target = default;
			var context = new GraphicsContext( Device, drawer, null );
			context.Track( color, ImageLayout.CopyDestination );
			for ( int frame = 0; frame < exposure.Buckets + 4; frame++ )
			{
				exposure.FrameUpdate( 0 );
				var list = Device.BeginCommandList( QueueType.Graphics, "Count" );
				context.Begin( list );
				if ( !target.IsValid ) target = context.CreateTarget( Size, Size, Format.RGBA8Unorm, name: "Target" );
				context.SetTarget( target );
				exposure.Draw( context, shader, color, 0, 0, Size, Size, multisampled ? 4 : 1 );
				context.Finish();
				Device.Wait( Device.Submit( list ) );
			}

			exposure.FrameUpdate( 0 );

			var metered = MathF.Log2( multisampled ? 0.8f : 0.2125f * 0.8f + 0.7154f * 0.2f + 0.0721f * 0.2f );
			for ( int i = 0; i < exposure.Buckets; i++ )
			{
				var bucket = exposure.BucketAt( i );
				var expected = bucket.Min <= metered && metered <= bucket.Max ? 57 * 57 * (multisampled ? 4 : 1) : 0;
				Assert.AreEqual( expected, bucket.Pixels, $"bucket {i} ({bucket.Min}..{bucket.Max})" );
			}

			Assert.AreEqual( 0, errors.Count, string.Join( "; ", errors ) );
			context.Release();
			Device.Destroy( color );
		}
		finally
		{
			Device.WaitIdle();
			exposure.Dispose();
		}
	}

	/// <summary>
	/// Restarted (<see cref="AutoExposure.Restart"/>, a view drawing into a new destination), an exposure that metered bright
	/// frames meters dark ones as a fresh one does, frame by frame; one carrying its history on doesn't.
	/// </summary>
	[TestMethod]
	public void ARestartedExposureMetersAsAFreshOne()
	{
		using var backend = new BackendDevice( Device );
		using var drawer = new ShaderDrawer( backend );
		var restarted = new AutoExposure( Device );
		var fresh = new AutoExposure( Device );
		var carried = new AutoExposure( Device );
		try
		{
			var shader = backend.Shaders.Load( "shaders/tonemap_query.shader" );
			if ( shader is null ) Missing.Content( "tonemap_query isn't built" );

			TextureHandle Frame( float luminance, string name )
			{
				var pixels = new Half[Size * Size * 4];
				pixels.AsSpan().Fill( (Half)luminance );
				var texture = Device.CreateTexture( TextureInfo.Texture2D( Size, Size, Format.RGBA16Float, name: name ) );
				var upload = Device.BeginCommandList( QueueType.Graphics, name );
				upload.Barrier( TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.None, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
				upload.UpdateTexture( texture, MemoryMarshal.AsBytes( pixels.AsSpan() ), 0, 0, Size, Size );
				Device.Wait( Device.Submit( upload ) );
				return texture;
			}

			var bright = Frame( 4.0f, "Bright" );
			var dark = Frame( 0.05f, "Dark" );
			TextureHandle target = default;
			var context = new GraphicsContext( Device, drawer, null );
			context.Track( bright, ImageLayout.CopyDestination );
			context.Track( dark, ImageLayout.CopyDestination );
			var time = 1.0;

			void Count( TextureHandle color, params AutoExposure[] exposures )
			{
				foreach ( var exposure in exposures ) exposure.FrameUpdate( time );
				var list = Device.BeginCommandList( QueueType.Graphics, "Count" );
				context.Begin( list );
				if ( !target.IsValid ) target = context.CreateTarget( Size, Size, Format.RGBA8Unorm, name: "Target" );
				context.SetTarget( target );
				foreach ( var exposure in exposures ) exposure.Draw( context, shader, color, 0, 0, Size, Size );
				context.Finish();
				Device.Wait( Device.Submit( list ) );
				time += 1.0 / 60.0;
			}

			for ( int frame = 0; frame < 60; frame++ ) Count( bright, restarted, carried );
			Assert.AreNotEqual( 1.0f, restarted.Scale, "the bright frames moved it" );

			restarted.Restart();
			Assert.AreEqual( fresh.Scale, restarted.Scale, "restarted at a fresh one's exposure" );
			var differed = false;
			for ( int frame = 0; frame < 60; frame++ )
			{
				Count( dark, restarted, fresh, carried );
				Assert.AreEqual( fresh.Scale, restarted.Scale, $"frame {frame}: as a fresh one" );
				Assert.AreEqual( fresh.Target, restarted.Target, $"frame {frame}: its target too" );
				differed |= carried.Scale != fresh.Scale;
			}

			Assert.IsTrue( differed, "one carrying the bright history meters the dark frames otherwise" );
			context.Release();
			Device.Destroy( bright );
			Device.Destroy( dark );
		}
		finally
		{
			Device.WaitIdle();
			restarted.Dispose();
			fresh.Dispose();
			carried.Dispose();
		}
	}

	/// <summary>
	/// A frame picks its bucket as it begins (<see cref="AutoExposure.Reserve"/>, where native's pipeline picks it), so another
	/// count drawn while the frame draws takes the next one. Both counts land in their own buckets when metered the same
	/// way, and the prior count is discarded when a sample-mode switch changes the luminance calculation.
	/// </summary>
	[TestMethod]
	[DataRow( 1, 1, false )]
	[DataRow( 4, 4, false )]
	[DataRow( 1, 4, false )]
	[DataRow( 1, 4, true )]
	public void FramesPickTheirBucketAsTheyBegin( int otherSamples, int frameSamples, bool reserveSecond )
	{
		using var backend = new BackendDevice( Device );
		var errors = new List<string>();
		backend.Passes.Error = e => errors.Add( e );
		using var drawer = new ShaderDrawer( backend );
		var exposure = new AutoExposure( Device );
		try
		{
			var shader = backend.Shaders.Load( "shaders/tonemap_query.shader" );
			if ( shader is null ) Missing.Content( "tonemap_query isn't built" );

			// Luminance in consecutive log bins, starting from the first (or second after a previous count).
			var frame = Upload( MathF.Pow( 2, reserveSecond ? -6.8f : -7.6f ) );
			var other = Upload( MathF.Pow( 2, reserveSecond ? -6.0f : -6.8f ) );

			var context = new GraphicsContext( Device, drawer, null );
			context.Track( frame, ImageLayout.CopyDestination );
			context.Track( other, ImageLayout.CopyDestination );
			exposure.FrameUpdate( 0 );

			var list = Device.BeginCommandList( QueueType.Graphics, "Count" );
			context.Begin( list );
			var target = context.CreateTarget( Size, Size, Format.RGBA8Unorm, name: "Target" );
			context.SetTarget( target );
			if ( reserveSecond )
			{
				Assert.IsTrue( exposure.Draw( context, shader, frame, 0, 0, Size, Size, otherSamples ) );
				context.Finish();
				Device.Wait( Device.Submit( list ) );
				for ( int i = 0; i < 3; i++ ) exposure.FrameUpdate( 0 );
				list = Device.BeginCommandList( QueueType.Graphics, "Count with sample-mode change" );
				context.Begin( list );
				context.SetTarget( target );
			}
			var bucket = exposure.Reserve();
			Assert.AreEqual( reserveSecond ? 1 : 0, bucket );
			Assert.IsTrue( exposure.Draw( context, shader, other, 0, 0, Size, Size, otherSamples ) );
			Assert.IsTrue( exposure.Draw( context, shader, frame, 0, 0, Size, Size, frameSamples, bucket ) );
			Assert.IsFalse( exposure.Draw( context, shader, frame, 0, 0, Size, Size, frameSamples, bucket ), "a reservation counts once" );
			context.Finish();
			Device.Wait( Device.Submit( list ) );

			// Read three frames on
			for ( int i = 0; i < 3; i++ ) exposure.FrameUpdate( 0 );
			Assert.AreEqual( 57 * 57 * frameSamples, exposure.BucketAt( bucket ).Pixels, "the frame's reserved bucket" );
			var expected = otherSamples == frameSamples ? 57 * 57 * otherSamples : -1;
			Assert.AreEqual( expected, exposure.BucketAt( bucket + 1 ).Pixels, expected < 0 ? "a different metering mode invalidates the old count" : "the other count's bucket" );

			Assert.AreEqual( 0, errors.Count, string.Join( "; ", errors ) );
			context.Release();
			Device.Destroy( frame );
			Device.Destroy( other );
		}
		finally
		{
			Device.WaitIdle();
			exposure.Dispose();
		}
	}

	/// <summary>A frame of grey <paramref name="luminance"/>, left in <see cref="ImageLayout.CopyDestination"/>.</summary>
	TextureHandle Upload( float luminance )
	{
		var pixels = new Half[Size * Size * 4];
		pixels.AsSpan().Fill( (Half)luminance );
		var color = Device.CreateTexture( TextureInfo.Texture2D( Size, Size, Format.RGBA16Float, name: "Frame" ) );
		var upload = Device.BeginCommandList( QueueType.Graphics, "Frame" );
		upload.Barrier( TextureBarrier.Transition( color, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.None, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
		upload.UpdateTexture( color, MemoryMarshal.AsBytes( pixels.AsSpan() ), 0, 0, Size, Size );
		Device.Wait( Device.Submit( upload ) );
		return color;
	}
}
