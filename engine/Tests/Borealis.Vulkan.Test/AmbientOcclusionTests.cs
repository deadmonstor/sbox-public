using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Sandbox;

namespace BorealisVulkanTests;

/// <summary>
/// The game's ambient occlusion (<c>gtao_cs</c>, its passes recorded as the engine's <c>AmbientOcclusion</c> records them) on a
/// frame Borealis.Vulkan draws: a flat floor and a wall, the normals rebuilt from the depth prepass. Nothing in a view is special
/// about the screen's middle, so the occlusion of the surface there has no step from one row to the next.
/// </summary>
[TestClass]
[DoNotParallelize]
public class AmbientOcclusionTests : RenderGpuTest
{
	// GTAOConstants in gtao_cs (XeGTAO.h's layout), as AmbientOcclusion fills it; the shader works out the viewport's own
	// members (GetConstants), and some are kept only for the layout
#pragma warning disable CS0649
	struct Constants
	{
		public Vector2Int ViewportSize;
		public Vector2 ViewportPixelSize;
		public Vector2 DepthUnpackConsts;
		public Vector2 CameraTanHalfFOV;
		public Vector2 NDCToViewMul;
		public Vector2 NDCToViewAdd;
		public Vector2 NDCToViewMul_x_PixelSize;
		public float EffectRadius;
		public float EffectFalloffRange;
		public float RadiusMultiplier;
		public float TAABlendAmount;
		public float FinalValuePower;
		public float DenoiseBlurBeta;
		public float SampleDistributionPower;
		public float ThinOccluderCompensation;
		public float DepthMIPSamplingOffset;
		public int NoiseIndex;
	}
#pragma warning restore CS0649

	enum Pass { ViewDepthChain, MainPass, DenoiseSpatial, BilateralUpsample, ReconstructNormals }

	/// <summary>
	/// Records the AO passes at <c>AfterDepthPrepass</c>, where the engine's command list records them, into targets sized as
	/// the engine sizes them (the viewport over the scale, rounded down), and keeps the visibility the frame would read.
	/// </summary>
	sealed class AmbientOcclusionStages( BackendDevice backend, int width, int height, int scale ) : IRenderStages
	{
		public GpuTexture Result { get; private set; }

		readonly List<GpuTexture> made = new();

		GpuTexture Make( int w, int h, TextureFormat format, int mips = 1 )
		{
			var texture = backend.CreateTexture( TextureDesc.Target( w, h, format, 1, mips ) with { Storage = true }, "AO test" );
			made.Add( texture );
			return texture;
		}

		public void Release()
		{
			foreach ( var texture in made ) texture.Dispose();
		}

		static void Written( GpuContext rc, GpuTexture texture )
			=> rc.TextureBarrier( texture, GpuStage.ComputeShader, GpuAccess.ShaderWrite, GpuStage.ComputeShader, GpuAccess.ShaderRead | GpuAccess.ShaderWrite, TextureLayout.General );

		static void Fresh( GpuContext rc, GpuTexture texture )
			=> rc.TextureBarrier( texture, GpuStage.BottomOfPipe, 0, GpuStage.ComputeShader, GpuAccess.ShaderRead | GpuAccess.ShaderWrite, TextureLayout.General );

		static int Up( int a, int b ) => (a + b - 1) / b;

		public void Render( RenderStage stage, in StageTarget target )
		{
			if ( stage != RenderStage.AfterDepthPrepass ) return;

			var rc = target.Context;
			var shader = backend.MaterialFromShader( "shaders/passes/lighting/gtao_cs.shader" );
			var p = backend.CreateParameters();
			int aoW = Math.Max( 1, width / scale ), aoH = Math.Max( 1, height / scale );

			var depth = Make( aoW, aoH, TextureFormat.R32F, 5 );
			var ao0 = Make( aoW, aoH, TextureFormat.R16F );
			var ao1 = Make( aoW, aoH, TextureFormat.R16F );
			var normals = Make( aoW, aoH, TextureFormat.RGBA8888 );
			var full = scale > 1 ? Make( width, height, TextureFormat.R16F ) : null;
			foreach ( var t in made ) Fresh( rc, t );

			p.SetData( "GTAOConstants", new Constants { EffectRadius = 128, EffectFalloffRange = 1, RadiusMultiplier = 1.457f, FinalValuePower = 4, DenoiseBlurBeta = 1.2f, SampleDistributionPower = 2, ThinOccluderCompensation = 5, DepthMIPSamplingOffset = 3.3f } );
			p.Set( "ReferenceSlices", 0 );
			p.SetCombo( "D_QUALITY", 2 );
			for ( int mip = 0; mip < 5; mip++ ) p.Set( $"WorkingDepthMIP{mip}", depth, mip );
			p.Set( "WorkingDepth", depth );
			p.Set( "OutAOZ", ao0 );
			p.Set( "ResolutionScale", scale );

			// A thread for every 2x2 AO texels
			p.SetCombo( "D_PASS", (int)Pass.ViewDepthChain );
			rc.Dispatch( shader, p, Up( width, 2 * scale ), Up( height, 2 * scale ), 1 );
			Written( rc, depth );

			p.Set( "OutAONormals", normals );
			p.SetCombo( "D_PASS", (int)Pass.ReconstructNormals );
			rc.Dispatch( shader, p, aoW, aoH, 1 );
			Written( rc, normals );
			p.Set( "AONormals", normals );

			p.SetCombo( "D_PASS", (int)Pass.MainPass );
			rc.Dispatch( shader, p, aoW, aoH, 1 );
			Written( rc, ao0 );

			// Steps 1 and 2 in one dispatch, then 4
			var current = ao0;
			var next = ao1;
			p.SetCombo( "D_PASS", (int)Pass.DenoiseSpatial );
			foreach ( var (step, steps) in new[] { (1, 2), (4, 1) } )
			{
				p.Set( "AOZ", current );
				p.Set( "OutDenoised", next );
				p.Set( "SpatialStep", step );
				p.Set( "SpatialSteps", steps );
				rc.Dispatch( shader, p, aoW, aoH, 1 );
				Written( rc, next );
				(current, next) = (next, current);
			}

			if ( full is null )
			{
				Result = current;
				return;
			}

			// A thread for every 2x2 pixels
			p.Set( "AOZ", current );
			p.Set( "FullResAO", full );
			p.SetCombo( "D_PASS", (int)Pass.BilateralUpsample );
			rc.Dispatch( shader, p, Up( width, 2 ), Up( height, 2 ), 1 );
			Written( rc, full );
			Result = full;
		}
	}

	/// <summary>
	/// The AO of a floor and a wall seen from <paramref name="pitch"/> degrees down, at a 1 / <paramref name="scale"/> AO
	/// resolution, as a visibility per pixel (1 is none), and which pixels are on the surface the middle of the screen shows.
	/// </summary>
	float[] Render( int width, int height, int scale, float pitch, string name, out bool[] surface )
	{
		var view = new RenderView { Name = "AO test", FieldOfView = 90, ZNear = 4, ZFar = 8000, Viewport = new Rect( 0, 0, width, height ) };
		view.Rotation = Rotation.From( pitch, 0, 0 );
		view.Position = new Vector3( 0, 0, 64 );

		var hits = new int[width * height];
		var visibility = Render( view, width, height, scale, name, hits );

		var middle = hits[height / 2 * width + width / 2];
		surface = new bool[width * height];
		for ( int i = 0; i < surface.Length; i++ ) surface[i] = middle != 0 && hits[i] == middle;

		return visibility;
	}

	/// <summary>
	/// The AO of the floor and the wall from <paramref name="view"/>, as a visibility per pixel (1 is none), and into
	/// <paramref name="hits"/> which surface each pixel shows: 1 the floor, 2 the wall, 0 neither or too close to call.
	/// </summary>
	float[] Render( RenderView view, int width, int height, int scale, string name, int[] hits )
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		var stages = new AmbientOcclusionStages( backend, width, height, scale );
		try
		{
			using var system = new RenderSystem();
			using var target = ViewTarget.Create( new Vector2Int( width, height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "AO test" );
			var world = new RenderWorld();
			var material = backend.CreateMaterial( "AO test grey", Color.Gray );

			// A floor with its top at z 0, 4000 square, and a wall 400 ahead across the view, 1000 high
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, material ), new Transform( new Vector3( 0, 0, -2.5f ), Rotation.Identity, new Vector3( 40, 40, 0.05f ) ) ) );
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, material ), new Transform( new Vector3( 402.5f, 0, 500 ), Rotation.Identity, new Vector3( 0.05f, 40, 10 ) ) ) );

			backend.BeginFrame();
			RenderHost.Current.NextFrame();
			system.Render( world, view, target, stages );
			Device.WaitIdle();
			Assert.IsNotNull( stages.Result, "the AO passes recorded at AfterDepthPrepass" );

			var (texture, layout) = BackendDevice.Unwrap( stages.Result );
			var halfs = ReadBack( texture, layout );
			var visibility = new float[width * height];
			for ( int i = 0; i < visibility.Length; i++ ) visibility[i] = (float)BitConverter.ToHalf( halfs, i * 2 );

			// Which surface each pixel's centre ray meets first: the floor (z 0) or the wall (x 400). The rays spread from
			// the camera, or are parallel and start across the view when it's orthographic
			var halfX = view.Orthographic ? view.OrthoSize.x / 2 : MathF.Tan( (view.FieldOfView / 2).DegreeToRadian() );
			var halfY = view.Orthographic ? view.OrthoSize.y / 2 : halfX * height / width;
			for ( int y = 0; y < height; y++ )
			{
				for ( int x = 0; x < width; x++ )
				{
					var across = view.Rotation.Right * ((x + 0.5f) / width * 2 - 1) * halfX + view.Rotation.Up * (1 - (y + 0.5f) / height * 2) * halfY;
					var from = view.Orthographic ? view.Position + across : view.Position;
					var ray = view.Orthographic ? view.Rotation.Forward : (view.Rotation.Forward + across).Normal;
					var toFloor = ray.z < -1e-4f ? -from.z / ray.z : float.MaxValue;
					var toWall = ray.x > 1e-4f ? (400 - from.x) / ray.x : float.MaxValue;
					hits[y * width + x] = toFloor < toWall - 1 ? 1 : toWall < toFloor - 1 && from.z + ray.z * toWall < 1000 ? 2 : 0;
				}
			}

			var rgba = new byte[width * height * 4];
			for ( int i = 0; i < visibility.Length; i++ )
			{
				var v = (byte)Math.Clamp( visibility[i] * 255, 0, 255 );
				rgba[i * 4] = rgba[i * 4 + 1] = rgba[i * 4 + 2] = v;
				rgba[i * 4 + 3] = 255;
			}

			Save( rgba, width, height, name );
			return visibility;
		}
		finally
		{
			Device.WaitIdle();
			stages.Release();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>Per row, the mean visibility of the surface's pixels; NaN for a row with too few.</summary>
	static float[] SurfaceRows( float[] visibility, bool[] surface, int width, int height )
	{
		var rows = new float[height];
		for ( int y = 0; y < height; y++ )
		{
			double sum = 0;
			int count = 0;
			for ( int x = width / 8; x < width - width / 8; x++ )
			{
				if ( !surface[y * width + x] ) continue;
				sum += visibility[y * width + x];
				count++;
			}

			rows[y] = count > width / 2 ? (float)(sum / count) : float.NaN;
		}

		return rows;
	}

	/// <summary>
	/// How far the rows at the screen's middle break from their neighbours: the largest change in the step from one row to
	/// the next there (zero on a straight run, large where a row jumps), against the median of those over the surface's
	/// other rows.
	/// </summary>
	static (float Centre, float Typical) Kinks( float[] rows )
	{
		var centre = rows.Length / 2;
		float atCentre = 0;
		var others = new List<float>();
		for ( int y = 2; y < rows.Length; y++ )
		{
			if ( float.IsNaN( rows[y] ) || float.IsNaN( rows[y - 1] ) || float.IsNaN( rows[y - 2] ) ) continue;
			var kink = MathF.Abs( rows[y] - 2 * rows[y - 1] + rows[y - 2] );
			if ( Math.Abs( y - 1 - centre ) <= 1 ) atCentre = MathF.Max( atCentre, kink );
			else others.Add( kink );
		}

		others.Sort();
		return (atCentre, others.Count > 0 ? others[others.Count / 2] : 0);
	}

	void NoStepAtTheCentre( int width, int height, int scale, float pitch )
	{
		var name = $"ao-{width}x{height}-{scale}-{pitch}";
		var visibility = Render( width, height, scale, pitch, name, out var surface );
		var rows = SurfaceRows( visibility, surface, width, height );
		var centre = height / 2;
		Assert.IsFalse( float.IsNaN( rows[centre] ), "a surface crosses the screen's middle" );

		var (atCentre, typical) = Kinks( rows );
		var around = string.Join( " ", Enumerable.Range( centre - 4, 9 ).Select( y => $"{y}:{rows[y]:F4}" ) );
		Console.WriteLine( $"{name}: kink at the centre {atCentre:F4}, typical {typical:F4}; {around}" );
		Assert.IsTrue( atCentre <= 4 * typical + 0.002f, $"the AO's rows break at the middle of the screen by {atCentre:F4}, {typical:F4} typically: {around}" );

		// Below the middle as above it: the floor away from the wall is barely occluded
		var below = rows.Skip( centre + 2 ).Where( r => !float.IsNaN( r ) ).DefaultIfEmpty( 1 ).Min();
		if ( pitch > 0 ) Assert.IsTrue( below > 0.9f, $"the floor below the middle is occluded to {below:F3}" );
	}

	/// <summary>The floor at the screen's middle row, AO at full resolution, looking down.</summary>
	[TestMethod]
	public void FloorHasNoStepAtTheCentreFullResolution() => NoStepAtTheCentre( 320, 180, 1, 20 );

	/// <summary>The same at the game's default half resolution, which the denoiser and the upsample bring back.</summary>
	[TestMethod]
	public void FloorHasNoStepAtTheCentreHalfResolution() => NoStepAtTheCentre( 320, 180, 2, 20 );

	/// <summary>
	/// A third (the Medium level) and a quarter (Low) of the resolution, and an odd size: the AO's size is the viewport over
	/// the scale rounded down, exactly, wherever the shader works it out. 360 / 3 in floats came out 119 rows, a row short of
	/// the targets, and from the middle row down every pass read the row below its own: the floor under the middle went dark.
	/// </summary>
	[TestMethod]
	[DataRow( 640, 360, 3, 20f )]
	[DataRow( 1280, 720, 3, 20f )]
	[DataRow( 640, 360, 6, 20f )]
	[DataRow( 640, 360, 4, 20f )]
	[DataRow( 321, 181, 2, 20f )]
	public void FloorHasNoStepAtTheCentre( int width, int height, int scale, float pitch ) => NoStepAtTheCentre( width, height, scale, pitch );

	/// <summary>Looking level, the middle row on the wall, the floor's crease below it.</summary>
	[TestMethod]
	[DataRow( 2 )]
	[DataRow( 3 )]
	public void WallHasNoStepAtTheCentre( int scale ) => NoStepAtTheCentre( 320, 180, scale, 0 );

	/// <summary>
	/// The floor and the wall in an orthographic view 640 units wide, 45 degrees down at the crease between them, from
	/// <paramref name="distance"/> back along the view.
	/// </summary>
	float[] RenderOrthographic( int scale, float distance, int[] hits )
	{
		var view = new RenderView { Name = "AO test", Orthographic = true, OrthoSize = new Vector2( 640, 360 ), ZNear = 4, ZFar = 8000, Viewport = new Rect( 0, 0, OrthoWidth, OrthoHeight ) };
		view.Rotation = Rotation.From( 45, 0, 0 );
		view.Position = new Vector3( 400, 0, 0 ) - view.Rotation.Forward * distance;
		return Render( view, OrthoWidth, OrthoHeight, scale, $"ao-ortho-{scale}-{distance}", hits );
	}

	const int OrthoWidth = 640, OrthoHeight = 360;

	/// <summary>
	/// Orthographic views have linear depth and parallel rays: the open floor and wall aren't occluded, the crease between
	/// them is, and the same all along it.
	/// </summary>
	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 2 )]
	[DataRow( 4 )]
	public void OrthographicOccludesOnlyTheCrease( int scale )
	{
		var hits = new int[OrthoWidth * OrthoHeight];
		var visibility = RenderOrthographic( scale, 1000, hits );

		// Rows are the same distance from the crease all the way across, so compare the left, middle and right of each
		float Mean( int y, int x0, int x1 ) => Enumerable.Range( x0, x1 - x0 ).Average( x => visibility[y * OrthoWidth + x] );

		const int middle = OrthoHeight / 2;
		Assert.AreEqual( 2, hits[20 * OrthoWidth + OrthoWidth / 2], "the wall is at the top" );
		Assert.AreEqual( 1, hits[(OrthoHeight - 20) * OrthoWidth + OrthoWidth / 2], "the floor is at the bottom" );

		foreach ( var y in new[] { 20, middle - 12, middle + 12, OrthoHeight - 20 } )
		{
			float left = Mean( y, 40, 200 ), centre = Mean( y, 240, 400 ), right = Mean( y, 440, 600 );
			Console.WriteLine( $"scale {scale} row {y}: {left:F3} {centre:F3} {right:F3}" );
			Assert.AreEqual( centre, left, 0.03f, $"row {y} is as occluded on the left as in the middle" );
			Assert.AreEqual( centre, right, 0.03f, $"row {y} is as occluded on the right as in the middle" );

			if ( Math.Abs( y - middle ) > 100 ) Assert.IsTrue( centre > 0.9f, $"row {y} is in the open, occluded to {centre:F3}" );
			else Assert.IsTrue( centre < 0.75f, $"row {y} is by the crease, occluded to {centre:F3}" );
		}
	}

	/// <summary>Moving an orthographic camera along its view changes nothing it sees, so nor does the occlusion.</summary>
	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 2 )]
	public void OrthographicIsTheSameAtAnyDistance( int scale )
	{
		var hits = new int[OrthoWidth * OrthoHeight];
		var near = RenderOrthographic( scale, 600, hits );
		var far = RenderOrthographic( scale, 6000, hits );

		var difference = near.Zip( far, ( a, b ) => MathF.Abs( a - b ) ).Average();
		Console.WriteLine( $"scale {scale}: {difference:F4} apart on average" );
		Assert.IsTrue( difference < 0.01f, $"the occlusion from 600 and from 6000 away differ by {difference:F4} on average" );
	}
}
