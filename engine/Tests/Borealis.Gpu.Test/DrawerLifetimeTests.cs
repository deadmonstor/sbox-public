using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Source2.Shaders;
using System.Reflection;

namespace BorealisGpuTests;

/// <summary>
/// Pipelines a drawer makes for itself go with it, and a context's drawers (culls, skinning) go with the context: each new
/// game's views made contexts whose cull pipelines stayed on the device for good, about 18 a session.
/// </summary>
[TestClass]
public class DrawerLifetimeTests : GpuTest
{
	static ShaderFile CullShader( BackendDevice backend )
	{
		var shader = backend.Shaders.Load( "shaders/clutter_cull_cs.shader" );
		if ( shader is null ) Missing.Content( "clutter_cull_cs isn't compiled" );
		return shader;
	}

	[TestMethod]
	public void ADisposedDrawersPipelinesGo()
	{
		using var backend = new BackendDevice( Device );
		var drawer = new ShaderDrawer( backend );
		var variant = drawer.Variant( CullShader( backend ), new ShaderAttributes() );
		var before = Device.Pipelines.Count;
		var pipeline = drawer.ReflectedComputePipeline( variant );
		Assert.IsTrue( pipeline.IsValid );
		Assert.AreEqual( before + 1, Device.Pipelines.Count );

		drawer.Dispose();
		Assert.AreEqual( before, Device.Pipelines.Count, "the drawer's pipeline is destroyed" );
		Device.WaitIdle();
	}

	[TestMethod]
	public void ReplacedClassicShaderRetiresItsDrawerPipelineWithoutInvalidatingAHeldVariant()
	{
		var files = ShaderFileTests.Files;
		using var library = new ShaderLibrary( Device, files );
		using var defaults = new ShaderDefaults( Device );
		using var drawer = new ShaderDrawer( Device, library, defaults ) { MaterialObjects = false };
		const string path = "shaders/unlit.shader";
		var attributes = new ShaderAttributes();
		var previous = library.Load( path );
		var held = drawer.Variant( previous, attributes, "Default" );
		var unrelated = library.Load( "shaders/line.shader" );
		var unrelatedVariant = drawer.Variant( unrelated, attributes, "Forward" );
		var color = Device.CreateTexture( TextureInfo.RenderTarget( 4, 4, Format.RGBA8Unorm ) );
		try
		{
			var before = Device.Pipelines.Count;
			Record( held );
			Assert.AreEqual( before + 1, Device.Pipelines.Count );

			Assert.IsTrue( library.Add( path, files.Read( "shaders/line.shader" ) ) );
			var current = library.Load( path );
			Assert.AreNotSame( previous, current );
			Assert.IsTrue( library.IsRetiredFile( previous ) );
			Assert.IsFalse( library.IsRetiredFile( current ) );
			Assert.IsFalse( library.IsRetiredFile( unrelated ) );
			Device.BeginFrame();
			Assert.AreSame( unrelatedVariant, drawer.Variant( unrelated, attributes, "Forward" ) );
			Assert.AreEqual( before, Device.Pipelines.Count, "only the replaced shader's pipeline is pruned" );

			Record( held );
			Assert.AreEqual( before + 1, Device.Pipelines.Count, "the externally held variant can still draw" );
			Device.BeginFrame();
			Assert.IsNotNull( drawer.Variant( current, attributes, "Forward" ) );
			Assert.AreEqual( before, Device.Pipelines.Count, "drawing the old generation does not keep it cached" );
		}
		finally
		{
			Device.Destroy( color );
		}

		void Record( ShaderVariant variant )
		{
			var list = Device.BeginCommandList( QueueType.Graphics, "Classic shader retirement" );
			try
			{
				list.Barrier( TextureBarrier.Transition( color, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.None, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
				list.BeginRendering( [ColorTarget.Of( color, System.Numerics.Vector4.Zero )] );
				Assert.IsTrue( drawer.Draw( list, variant, attributes, Format.RGBA8Unorm, Format.Unknown, 1,
					new GeometryDraw { Topology = PrimitiveTopology.TriangleList, Count = 3 }, new( 0, 0, 4, 4 ) ) );
				list.EndRendering();
			}
			finally
			{
				list.Discard();
			}
		}
	}

	[TestMethod]
	public void ADisposedContextsDrawersGo()
	{
		using var backend = new BackendDevice( Device );
		var context = backend.CreateContext();
		var field = context.GetType().GetField( "cullDrawer", BindingFlags.NonPublic | BindingFlags.Instance );
		Assert.IsNotNull( field );
		// Disposed by the context (a second dispose does nothing)
		using var drawer = new ShaderDrawer( backend );
		field.SetValue( context, drawer );
		var before = Device.Pipelines.Count;
		drawer.ReflectedComputePipeline( drawer.Variant( CullShader( backend ), new ShaderAttributes() ) );
		Assert.AreEqual( before + 1, Device.Pipelines.Count );

		context.Dispose();
		Assert.AreEqual( before, Device.Pipelines.Count, "the context's cull drawer and its pipeline are gone" );
		Assert.IsNull( field.GetValue( context ) );
		Device.WaitIdle();
	}
}
