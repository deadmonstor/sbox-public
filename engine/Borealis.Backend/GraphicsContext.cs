using Borealis.Gpu;
using Borealis.Source2.Shaders;
using System.Linq;
using System.Runtime.InteropServices;
using Num = System.Numerics;

namespace Borealis.Backend;

/// <summary>
/// Immediate drawing on Borealis.Gpu in the shape the engine's <c>Graphics</c> calls take: bind a colour target, clear
/// it, draw with a compiled shader and named attributes, grab a copy of the target, generate mips. It records into one
/// command list, opens rendering scopes lazily around draws and tracks each texture's layout, so callers never write a
/// barrier. What a <c>Graphics</c> backend on Borealis.Gpu lowers the UI's command lists to (stage 1 of
/// docs/reference/borealis-gpu-path.md).
/// </summary>
/// <remarks>
/// Layouts are tracked per texture, not per mip, and recording order is assumed to be submission order, as
/// <see cref="BackendContext"/> assumes. Textures this context didn't create are taken to be in
/// <see cref="ImageLayout.ShaderRead"/> when it first sees them, unless <see cref="Track"/> says otherwise.
/// </remarks>
public sealed class GraphicsContext
{
	readonly Device gpu;
	readonly ShaderDrawer drawer;
	readonly Dictionary<TextureHandle, ImageLayout> layouts = new();
	enum ViewRole { Mip, Sampled, Storage }
	readonly record struct ViewRange( int First, int Count, ViewRole Role );
	readonly Dictionary<TextureHandle, Dictionary<ViewRange, TextureViewHandle>> viewsByTexture = new();

	// Changes to attachment bindings or to non-readable layouts invalidate the readable sets.
	int layoutEpoch;
	const int ReadableKept = 4;
	readonly (ShaderAttributes Attributes, ShaderVariant Variant, (int Revision, ShaderAttributes Under, int UnderRevision) Stamp, int Epoch)[] readableSets = new (ShaderAttributes, ShaderVariant, (int, ShaderAttributes, int), int)[ReadableKept];
	readonly Dictionary<(ShaderFile Shader, string Mode), string> namedModes = new();
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShaderVariant, Dictionary<int, ShaderResourceKind>> texturePlans = new();
	int readableNext;

	Format targetFormat, depthFormat;
	int targetSamples;
	readonly List<TextureHandle> owned = new();
	BufferHandle quadIndices;
	bool rendering;

	/// <summary>The list everything records into.</summary>
	public CommandList List { get; private set; }

	/// <summary>The bound colour target; default when none is.</summary>
	public TextureHandle Target { get; private set; }

	/// <summary>
	/// The depth target bound with it, or default. A draw whose shader tests or writes depth gets it in its scope (read-only
	/// when it only tests); others draw without it. Bound with no colour target, every draw's scope has it: drawing into
	/// depth alone, as a shadow map or a depth prepass is drawn.
	/// </summary>
	public TextureHandle Depth { get; private set; }

	/// <summary>The array layer or cube face of <see cref="Depth"/> drawn to: a shadow map's slice.</summary>
	public int DepthSlice { get; private set; }

	/// <summary>
	/// The shader mode draws ask for by name (<c>Depth</c> in a shadow map or a prepass), as a native layer's mode: a shader
	/// without it doesn't draw, as native skips a material with no such mode. Null (the default) draws each shader's first
	/// mode.
	/// </summary>
	public string Mode { get; set; }

	// The open scope's depth: none, read-only or written
	enum DepthUse { None, ReadOnly, Write }
	DepthUse scopeDepth;

	// The mips of the open scope's attachments its draws sample (none of them mip 0, which is drawn to): in ShaderRead while
	// it's open, back in the attachment's layout when it ends
	ulong scopeTargetMips, scopeDepthMips;

	// The mips of the open scope's colour target its draws write as storage images (again not mip 0): in General while it's open
	ulong scopeTargetStorageMips;

	/// <summary>Where draws land in the target, and what shaders read as <c>Source( Viewport )</c>: x, y, width, height.</summary>
	public Num.Vector4 Viewport { get; set; }

	/// <summary>Draws issued, for reports.</summary>
	public int Draws { get; private set; }

	/// <summary>A context recording into <paramref name="list"/>.</summary>
	public GraphicsContext( Device gpu, ShaderDrawer drawer, CommandList list )
	{
		this.gpu = gpu;
		this.drawer = drawer;
		List = list;
	}

	/// <summary>The drawer binding shaders.</summary>
	public ShaderDrawer Drawer => drawer;

	/// <summary>
	/// Record into <paramref name="list"/> from now on, with no target bound: the next block of drawing, submitted after
	/// the last. Texture layouts carry over, so the list has to be submitted after the previous one.
	/// </summary>
	public void Begin( CommandList list )
	{
		List = list;
		rendering = false;
		scopeTargetMips = scopeDepthMips = scopeTargetStorageMips = 0;
		Target = default;
		Depth = default;
		DepthSlice = 0;
		SrgbWrite = false;
		Viewport = default;
		dispatched.Clear();
		deferredChain = default;
		ReleaseIdleScratch();
	}

	/// <summary>
	/// Seconds and device frames a scratch texture kept at the target's size (<see cref="resolvedTarget"/>,
	/// <see cref="targetCopy"/>) goes unused before it's destroyed: a game uses them most
	/// frames; the menu after one, nothing does, and they'd keep a screen's worth of video memory each.
	/// </summary>
	internal static double ScratchIdleSeconds { get; set; } = 20;

	internal static ulong ScratchIdleFrames { get; set; } = 120;

	// When each scratch texture was last used: Stopwatch ticks and the device frame
	long resolvedUsed, copyUsed, scratchChecked;
	ulong resolvedFrame, copyFrame;

	/// <summary>Scratch textures it holds now, for tests.</summary>
	internal int ScratchTextures => (resolvedTarget.IsValid ? 1 : 0) + (targetCopy.IsValid ? 1 : 0);

	// At a block's start, now and then: what's gone unused long enough was last recorded into a list submitted long since
	void ReleaseIdleScratch()
	{
		if ( !resolvedTarget.IsValid && !targetCopy.IsValid ) return;
		var now = System.Diagnostics.Stopwatch.GetTimestamp();
		if ( (now - scratchChecked) < System.Diagnostics.Stopwatch.Frequency * Math.Min( ScratchIdleSeconds, 1 ) ) return;
		scratchChecked = now;
		DropIfIdle( ref resolvedTarget, resolvedUsed, resolvedFrame, now );
		DropIfIdle( ref targetCopy, copyUsed, copyFrame, now );
	}

	void DropIfIdle( ref TextureHandle texture, long used, ulong frame, long now )
	{
		if ( !texture.IsValid || System.Diagnostics.Stopwatch.GetElapsedTime( used, now ).TotalSeconds < ScratchIdleSeconds || gpu.FrameNumber - Math.Min( frame, gpu.FrameNumber ) < ScratchIdleFrames ) return;
		owned.Remove( texture );
		Forget( texture );
		gpu.Destroy( texture );
		texture = default;
	}

	/// <summary>The layout a texture is in at this point of the recording, as tracked.</summary>
	public ImageLayout LayoutOf( TextureHandle texture ) => Layout( texture );

	/// <summary>Say which layout a texture is in now, for textures made or used outside this context.</summary>
	public void Track( TextureHandle texture, ImageLayout layout ) => SetLayout( texture, layout );

	/// <summary>
	/// Before work recorded straight into <see cref="List"/> (a stretch blit, a vendor upscaler through
	/// <see cref="CommandList.BeginNative"/>): end any rendering scope and move <paramref name="texture"/> to
	/// <paramref name="layout"/>, where it's tracked after. One the work writes (<paramref name="written"/>) is made readable
	/// before a later draw samples it, as a dispatch's are.
	/// </summary>
	public void PrepareNative( TextureHandle texture, ImageLayout layout, bool written )
	{
		EndScope();
		Transition( texture, layout );
		if ( written ) dispatched.Add( texture );
	}

	/// <summary>Stop tracking a texture that's about to be destroyed, and destroy the views made of it.</summary>
	public void Forget( TextureHandle texture )
	{
		layouts.Remove( texture );
		dispatched.Remove( texture );
		if ( !viewsByTexture.Remove( texture, out var views ) ) return;
		foreach ( var view in views.Values )
		{
			viewMips.Remove( view );
			gpu.TryDestroy( view );
		}
	}

	/// <summary>
	/// A 2D colour target that can also be sampled, copied and written by compute (for its mips), owned by this
	/// context until <see cref="Release"/>. Its contents start undefined.
	/// </summary>
	public TextureHandle CreateTarget( int width, int height, Format format, int mips = 1, string name = null )
	{
		var info = TextureInfo.RenderTarget( width, height, format, name: name );
		info.Mips = Math.Max( mips, 1 );
		info.Usage |= TextureUsage.Storage;
		var texture = gpu.CreateTexture( info );
		SetLayout( texture, ImageLayout.Undefined );
		owned.Add( texture );
		return texture;
	}

	/// <summary>
	/// Bind <paramref name="texture"/> as the colour target, with the viewport covering it, as setting
	/// <c>Graphics.RenderTarget</c> does.
	/// </summary>
	public void SetTarget( TextureHandle texture ) => SetTarget( texture, default );

	/// <summary>
	/// Bind <paramref name="texture"/> as the colour target and <paramref name="depth"/> (default for none) as its depth, with
	/// the viewport covering the colour, as setting <c>Graphics.RenderTarget</c> to a target with both does.
	/// </summary>
	public void SetTarget( TextureHandle texture, TextureHandle depth ) => SetTarget( texture, depth, false );

	/// <summary>
	/// <see cref="SetTarget(TextureHandle, TextureHandle)"/>, writing the colour through its sRGB view when
	/// <paramref name="srgb"/> and its format has one: the hardware encodes what's drawn, as a Source 2 target with sRGB
	/// writes does.
	/// </summary>
	public void SetTarget( TextureHandle texture, TextureHandle depth, bool srgb ) => SetTarget( texture, depth, srgb, 0 );

	/// <summary>
	/// <see cref="SetTarget(TextureHandle, TextureHandle, bool)"/>, drawing into layer <paramref name="depthSlice"/> of the
	/// depth. <paramref name="texture"/> may be default with a depth: drawing into depth alone, the viewport covering it.
	/// </summary>
	public void SetTarget( TextureHandle texture, TextureHandle depth, bool srgb, int depthSlice )
	{
		if ( !texture.IsValid && !depth.IsValid ) throw new ArgumentException( "Neither a colour nor a depth target" );
		srgb = srgb && texture.IsValid && gpu.InfoOf( texture ).Format.HasSrgb();
		if ( Target == texture && Depth == depth && SrgbWrite == srgb && DepthSlice == depthSlice ) return;
		EndScope();
		if ( Target != texture || Depth != depth ) layoutEpoch++;
		Target = texture;
		Depth = depth;
		DepthSlice = depthSlice;
		SrgbWrite = srgb;
		var info = gpu.InfoOf( texture.IsValid ? texture : depth );
		Viewport = new Num.Vector4( 0, 0, info.Width, info.Height );
		targetFormat = !texture.IsValid ? Format.Unknown : srgb ? info.Format.Srgb() : info.Format;
		targetSamples = info.Samples;
		depthFormat = depth.IsValid ? gpu.InfoOf( depth ).Format : Format.Unknown;
	}

	/// <summary>Whether the colour target is written through its sRGB view (<see cref="SetTarget(TextureHandle, TextureHandle, bool)"/>).</summary>
	public bool SrgbWrite { get; private set; }

	/// <summary>The colour target's format as drawing sees it: its sRGB twin while <see cref="SrgbWrite"/>; none for depth alone.</summary>
	Format TargetFormat => targetFormat;

	/// <summary>The targets' samples: a multisampled frame's when drawing inside one (a camera's stage).</summary>
	int TargetSamples => targetSamples;

	/// <summary>Fill the whole target with <paramref name="color"/>. Nothing with depth alone bound.</summary>
	public void Clear( Num.Vector4 color )
	{
		if ( !Target.IsValid ) return;
		EndScope();
		TransitionForWrite( Target, ImageLayout.CopyDestination );
		List.ClearTexture( Target, color );
	}

	/// <summary>
	/// Clear the bound depth to 0 (the far plane: depth is reversed, as native's clears it) and its stencil to 0, as
	/// <c>Graphics.Clear</c> asked to clear depth or stencil does. Nothing without a depth bound.
	/// </summary>
	public void ClearDepth()
	{
		if ( !Depth.IsValid ) return;
		EndScope();
		TransitionForWrite( Depth, ImageLayout.DepthTarget );
		var depth = new DepthTarget { Texture = Depth, Layer = DepthSlice, Load = LoadOp.Clear, Store = StoreOp.Store };
		if ( Target.IsValid )
		{
			TransitionForWrite( Target, ImageLayout.ColorTarget );
			List.BeginRendering( [new ColorTarget { Texture = Target, Load = LoadOp.Load, Store = StoreOp.Store, Srgb = SrgbWrite }], depth );
		}
		else List.BeginRendering( [], depth );
		List.EndRendering();
	}

	/// <summary>
	/// Draw <paramref name="instances"/> instances of a quad (indices 0, 1, 2, 0, 2, 3) into the target, as
	/// <c>Graphics.DrawIndexedInstanced</c> does with the painter's quad index buffer.
	/// </summary>
	public bool DrawQuadInstances( ShaderFile shader, ShaderAttributes attributes, int instances )
	{
		if ( !quadIndices.IsValid )
		{
			quadIndices = gpu.CreateBuffer( new BufferInfo { Size = 6 * 4, Usage = BufferUsage.Index, Name = "Quad indices" } );
			gpu.WriteBuffer<uint>( quadIndices, [0, 1, 2, 0, 2, 3] );
		}

		return DrawIndexedInstanced( shader, attributes, quadIndices, 6, instances );
	}

	/// <summary>Draw <paramref name="instances"/> instances of <paramref name="indexCount"/> 32-bit indices into the target.</summary>
	public bool DrawIndexedInstanced( ShaderFile shader, ShaderAttributes attributes, BufferHandle indices, int indexCount, int instances )
	{
		if ( !ModeOf( shader, out var mode ) || !HasTarget( shader ) ) return false;
		var depth = BeginScope( shader, attributes, mode, out var variant );
		Draws++;
		return Drawn( attributes, drawer.DrawIndexedInstanced( List, variant, attributes, TargetFormat, depth, TargetSamples, indices, indexCount, instances, Viewport ) );
	}

	/// <summary>
	/// Draw a screen-space rectangle (x, y, width, height) in one colour, as <c>Graphics.DrawQuad</c> does: four
	/// <see cref="VertexStreamLayout.EngineVertex"/>es as a strip, uvs 0..1. <paramref name="color"/> is the vertex
	/// colour's four bytes, red in the lowest, as the engine's <c>Color32</c> holds them.
	/// </summary>
	public bool DrawQuad( ShaderFile shader, ShaderAttributes attributes, Num.Vector4 rect, uint color )
	{
		var c = new Rgba( color );
		ReadOnlySpan<EngineVertex> vertices =
		[
			new( new Num.Vector3( rect.X, rect.Y, 0 ), c, new Num.Vector4( 0, 0, 0, 0 ) ),
			new( new Num.Vector3( rect.X + rect.Z, rect.Y, 0 ), c, new Num.Vector4( 1, 0, 0, 0 ) ),
			new( new Num.Vector3( rect.X, rect.Y + rect.W, 0 ), c, new Num.Vector4( 0, 1, 0, 0 ) ),
			new( new Num.Vector3( rect.X + rect.Z, rect.Y + rect.W, 0 ), c, new Num.Vector4( 1, 1, 0, 0 ) ),
		];

		return DrawVertices( shader, attributes, MemoryMarshal.AsBytes( vertices ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip );
	}

	/// <summary>
	/// Draw <paramref name="count"/> vertices of <paramref name="layout"/> from the CPU into the target, as the engine's
	/// <c>Graphics.Draw</c> does with vertices it's handed.
	/// </summary>
	public bool DrawVertices( ShaderFile shader, ShaderAttributes attributes, ReadOnlySpan<byte> vertices, VertexStreamLayout layout, int count, PrimitiveTopology topology )
	{
		if ( !ModeOf( shader, out var mode ) || !HasTarget( shader ) ) return false;
		var depth = BeginScope( shader, attributes, mode, out var variant );

		// Padded by a triangle's vertices: a draw that expands primitives reads each through per-instance streams, and a
		// device checking bounds by the stream's whole step would read the last one's other corners as zeros
		var upload = List.AllocateUpload( vertices.Length + 3 * layout.Stride, 16 );
		vertices.CopyTo( upload.Data );
		Draws++;

		// CPU vertices draw with the identity transform unless the draw sets its own, as native's do
		if ( attributes.Get( TransformBufferId ) is null ) attributes.Set( TransformBufferName, IdentityTransform() );
		return Drawn( attributes, drawer.Draw( List, variant, attributes, TargetFormat, depth, TargetSamples, upload.Buffer, upload.Offset, layout, count, topology, Viewport ) );
	}

	/// <summary>
	/// Draw <paramref name="count"/> vertices of <paramref name="layout"/> from <paramref name="vertices"/> at
	/// <paramref name="offset"/> into the target, as <see cref="DrawVertices"/> draws CPU vertices: for one that expands
	/// primitives, the buffer holds a primitive's worth past the last.
	/// </summary>
	public bool DrawBuffer( ShaderFile shader, ShaderAttributes attributes, BufferHandle vertices, long offset, VertexStreamLayout layout, int count, PrimitiveTopology topology )
	{
		if ( !ModeOf( shader, out var mode ) || !HasTarget( shader ) ) return false;
		var depth = BeginScope( shader, attributes, mode, out var variant );
		Draws++;
		if ( attributes.Get( TransformBufferId ) is null ) attributes.Set( TransformBufferName, IdentityTransform() );
		return Drawn( attributes, drawer.Draw( List, variant, attributes, TargetFormat, depth, TargetSamples, vertices, offset, layout, count, topology, Viewport ) );
	}

	/// <summary>
	/// Draw <paramref name="instances"/> instances of a model's draw call into the target: <paramref name="indexCount"/>
	/// 32-bit indices from <paramref name="firstIndex"/>, its vertices of <paramref name="layout"/> in
	/// <paramref name="vertices"/> from <paramref name="baseVertex"/>, as <c>Graphics.DrawModelInstanced</c> draws a model.
	/// With the identity transform unless the draw sets its own, as <see cref="DrawVertices"/>.
	/// </summary>
	public bool DrawIndexed( ShaderFile shader, ShaderAttributes attributes, BufferHandle vertices, VertexStreamLayout layout, BufferHandle indices, int firstIndex, int indexCount, int baseVertex, int instances )
	{
		if ( !ModeOf( shader, out var mode ) || !HasTarget( shader ) ) return false;
		var depth = BeginScope( shader, attributes, mode, out var variant );
		Draws++;
		if ( attributes.Get( TransformBufferId ) is null ) attributes.Set( TransformBufferName, IdentityTransform() );
		return Drawn( attributes, drawer.DrawIndexed( List, variant, attributes, TargetFormat, depth, TargetSamples, vertices, layout, indices, firstIndex, indexCount, baseVertex, instances, Viewport ) );
	}

	/// <summary>
	/// Draw <paramref name="draw"/>'s geometry into the target (<see cref="ShaderDrawer.Draw(CommandList, ShaderFile, ShaderAttributes, Format, Format, int, in GeometryDraw, Num.Vector4, string)"/>):
	/// what the engine's vertex-buffer, indexed and indirect draws lower to. With the identity transform unless the draw
	/// sets its own, as <see cref="DrawVertices"/>.
	/// </summary>
	public bool Draw( ShaderFile shader, ShaderAttributes attributes, in GeometryDraw draw )
	{
		if ( !ModeOf( shader, out var mode ) || !HasTarget( shader ) ) return false;
		var depth = BeginScope( shader, attributes, mode, out var variant );
		Draws++;
		if ( attributes.Get( TransformBufferId ) is null ) attributes.Set( TransformBufferName, IdentityTransform() );
		return Drawn( attributes, drawer.Draw( List, variant, attributes, TargetFormat, depth, TargetSamples, draw, Viewport ) );
	}

	/// <summary>
	/// Draw <paramref name="draw"/>'s geometry with a material whose shader is a surface alone (no compiled <c>.shader</c>:
	/// standard, skin, glass), as Borealis's scene draws it (<see cref="ShaderDrawer.DrawSurface"/>), into the target in
	/// <see cref="Mode"/>: what the engine's draws lower to for such a material. With the identity transform unless the draw
	/// sets its own, as <see cref="DrawVertices"/>.
	/// </summary>
	public bool DrawSurface( SurfaceMaterial material, ShaderAttributes attributes, in GeometryDraw draw )
	{
		if ( !Target.IsValid && !Depth.IsValid ) return false;
		var depth = BeginScope( material, attributes );
		if ( attributes.Get( TransformBufferId ) is null ) attributes.Set( TransformBufferName, IdentityTransform() );
		if ( !drawer.DrawSurface( List, material, attributes, TargetFormat, depth, TargetSamples, draw, Viewport, Mode ) ) return false;
		Draws++;
		return true;
	}

	/// <summary>
	/// <see cref="DrawSurface(SurfaceMaterial, ShaderAttributes, in GeometryDraw)"/> of <paramref name="count"/> vertices of
	/// <paramref name="layout"/> from the CPU, as <see cref="DrawVertices"/> draws them for a shader.
	/// </summary>
	public bool DrawSurfaceVertices( SurfaceMaterial material, ShaderAttributes attributes, ReadOnlySpan<byte> vertices, VertexStreamLayout layout, int count, PrimitiveTopology topology )
	{
		if ( !Target.IsValid && !Depth.IsValid ) return false;
		var upload = List.AllocateUpload( vertices.Length, 16 );
		vertices.CopyTo( upload.Data );
		return DrawSurface( material, attributes, new GeometryDraw { Vertices = upload.Buffer, VertexOffset = upload.Offset, Layout = layout, Count = count, Topology = topology } );
	}

	/// <summary>Said once, the first time a draw is skipped for having no target (<see cref="HasTarget"/>).</summary>
	public Action<string> Warn { get; set; } = message => Console.WriteLine( message );

	bool warnedNoTarget;

	/// <summary>
	/// Whether a colour or depth target is bound to draw into. A draw with neither is skipped, said once: what a camera's
	/// command list draws at <c>AfterDepthPrepass</c>, a stage Borealis gives no targets (GAMMA's mirror glass), where Source 2
	/// draws into the frame's colour and depth before the opaque pass.
	/// </summary>
	bool HasTarget( ShaderFile shader )
	{
		if ( Target.IsValid || Depth.IsValid ) return true;
		if ( !warnedNoTarget )
		{
			warnedNoTarget = true;
			Warn?.Invoke( $"Borealis.Gpu: a draw of {shader.Name} had no target bound (a camera's AfterDepthPrepass stage, which draws no colour or depth here); draws like it are skipped" );
		}

		return false;
	}

	/// <summary>
	/// The mode a draw of <paramref name="shader"/> draws: its first (null) when no <see cref="Mode"/> is asked for, else that
	/// mode's name as the shader spells it. False when the shader has no such mode, and the draw is skipped.
	/// </summary>
	/// <summary>
	/// Whether a draw with <paramref name="surface"/> (a surface material) or else <paramref name="shader"/> and these attributes,
	/// into the bound targets in <see cref="Mode"/>, reads its instance's index (<c>SV_InstanceID</c>): leaving some of its
	/// instances out would change what the rest draw. True when it can't tell.
	/// </summary>
	public bool ReadsInstanceIndex( ShaderFile shader, SurfaceMaterial surface, ShaderAttributes attributes )
	{
		if ( surface is not null ) return drawer.SurfaceReadsInstanceIndex( surface, attributes, TargetFormat, Mode );
		return shader is null || !ModeOf( shader, out var mode ) || drawer.ReadsInstanceIndex( shader, attributes, mode );
	}

	bool ModeOf( ShaderFile shader, out string mode )
	{
		mode = null;
		if ( Mode is null ) return true;
		if ( namedModes.TryGetValue( (shader, Mode), out mode ) ) return mode is not null;
		if ( namedModes.Count >= 1024 ) namedModes.Clear();
		var modes = shader.Modes;
		for ( int i = 0; i < modes.Count; i++ )
		{
			var candidate = modes[i];
			if ( !string.Equals( candidate.Name, Mode, StringComparison.OrdinalIgnoreCase ) ) continue;
			mode = namedModes[(shader, Mode)] = candidate.Name;
			return true;
		}

		// The error shader draws every mode with its one (ShaderFile.Mode)
		mode = namedModes[(shader, Mode)] = shader.IsErrorShader && modes.Count > 0 ? modes[0].Name : null;
		return mode is not null;
	}

	/// <summary>
	/// Count the samples that pass into occlusion query <paramref name="query"/> without binding any attachments. Auto
	/// exposure's <c>tonemap_query</c> has colour writes and depth testing off; its extent is the bound colour target's.
	/// </summary>
	public bool DrawCounted( ShaderFile shader, ShaderAttributes attributes, ReadOnlySpan<byte> vertices, VertexStreamLayout layout, int count, PrimitiveTopology topology, OcclusionQueries queries, int query )
	{
		if ( !Target.IsValid ) throw new InvalidOperationException( "No colour target is bound." );
		var variant = shader is null ? null : drawer.Variant( shader, attributes );
		if ( variant is not { Vertex.Bytecode: not null, Pixel.Bytecode: not null } || variant.Expansion.Expands ) return false;
		EndScope();

		foreach ( var (_, value) in attributes.Textures )
		{
			if ( value is TextureHandle texture ) Transition( texture, ImageLayout.ShaderRead );
		}

		var info = gpu.InfoOf( Target );
		List.ResetQueries( queries, query, 1 );
		List.BeginRenderingWithoutAttachments( info.Width, info.Height );

		var upload = List.AllocateUpload( vertices.Length, 16 );
		vertices.CopyTo( upload.Data );
		List.BeginQuery( queries, query );
		Draws++;
		var drawsBefore = List.Counts.Draws;
		var drawn = drawer.Draw( List, variant, attributes, Format.Unknown, Format.Unknown, 1, upload.Buffer, upload.Offset, layout, count, topology, Viewport );
		List.EndQuery( queries, query );
		List.EndRendering();
		return drawn && List.Counts.Draws > drawsBefore;
	}

	/// <summary>Fill a whole texture with <paramref name="color"/>, bound or not.</summary>
	public void ClearTexture( TextureHandle texture, Num.Vector4 color )
	{
		EndScope();
		TransitionForWrite( texture, ImageLayout.CopyDestination );
		List.ClearTexture( texture, color );
	}

	/// <summary>
	/// Copy the viewport's part of the target into mip 0 of <paramref name="destination"/>, from its corner, as
	/// <c>Graphics.GrabFrameTexture</c> resolves the frame into a texture of its own.
	/// </summary>
	public void CopyTarget( TextureHandle destination )
	{
		var width = (int)Viewport.Z;
		var height = (int)Viewport.W;
		EndScope();
		Transition( Target, ImageLayout.CopySource );

		// A multisampled target is resolved first, into a texture of its own size and format (blits take one sample); straight
		// into the destination when that is the whole target's size and format (a frame grab), the same texels without the copy
		var source = Target;
		var info = gpu.InfoOf( Target );
		if ( info.Samples > 1 && ResolvesInto( info, destination ) )
		{
			TransitionForWrite( destination, ImageLayout.CopyDestination );
			List.ResolveTexture( Target, destination );
			return;
		}

		if ( info.Samples > 1 )
		{
			if ( !resolvedTarget.IsValid || gpu.InfoOf( resolvedTarget ) is var kept && (kept.Width != info.Width || kept.Height != info.Height || kept.Format != info.Format) )
			{
				if ( resolvedTarget.IsValid )
				{
					owned.Remove( resolvedTarget );
					layouts.Remove( resolvedTarget );
					gpu.Destroy( resolvedTarget );
				}

				resolvedTarget = gpu.CreateTexture( TextureInfo.RenderTarget( info.Width, info.Height, info.Format, name: "Resolved target" ) );
				SetLayout( resolvedTarget, ImageLayout.Undefined );
				owned.Add( resolvedTarget );
			}

			resolvedUsed = System.Diagnostics.Stopwatch.GetTimestamp();
			resolvedFrame = gpu.FrameNumber;
			TransitionForWrite( resolvedTarget, ImageLayout.CopyDestination );
			List.ResolveTexture( Target, resolvedTarget );
			Transition( resolvedTarget, ImageLayout.CopySource );
			source = resolvedTarget;
		}

		// A destination already in CopyDestination (cleared, or copied into) still needs its last write finished first
		TransitionForWrite( destination, ImageLayout.CopyDestination );
		List.Blit( source, ((int)Viewport.X, (int)Viewport.Y, width, height), destination, (0, 0, width, height), Filter.Nearest );
	}

	/// <summary>
	/// Whether the viewport is the whole of a multisampled target (<paramref name="info"/>) and <paramref name="destination"/>'s
	/// first mip is its size and format, single-sampled and of one layer, so the target resolves straight into it.
	/// </summary>
	bool ResolvesInto( in TextureInfo info, TextureHandle destination )
	{
		if ( Viewport.X != 0 || Viewport.Y != 0 || (int)Viewport.Z != info.Width || (int)Viewport.W != info.Height ) return false;
		var to = gpu.InfoOf( destination );
		return to.Width == info.Width && to.Height == info.Height && to.Format == info.Format && to.Samples <= 1 && to.Layers <= 1 && to.Dimension == TextureDimension.Texture2D;
	}

	// A multisampled target's colour resolved for CopyTarget
	TextureHandle resolvedTarget;

	// The target's colour as it was before a draw that samples it (BeginScope), and the attributes it stands in for there,
	// each with the mip 0 view it replaced (default where the attribute named the target itself)
	TextureHandle targetCopy;
	readonly List<(string Name, TextureViewHandle View)> sampledTargets = new();

	/// <summary>
	/// The target copied (resolved, if it's multisampled) into a texture of its size, format and mips kept for it, readable:
	/// every mip with <paramref name="allMips"/> (a binding of the whole target), else mip 0 alone (views of that mip).
	/// </summary>
	TextureHandle TargetCopy( bool allMips )
	{
		EndScope();
		var info = gpu.InfoOf( Target );
		var mips = info.Samples > 1 ? 1 : Math.Max( info.Mips, 1 );
		if ( !targetCopy.IsValid || gpu.InfoOf( targetCopy ) is var kept && (kept.Width != info.Width || kept.Height != info.Height || kept.Format != info.Format || kept.Mips != mips) )
		{
			if ( targetCopy.IsValid )
			{
				owned.Remove( targetCopy );
				Forget( targetCopy );
				gpu.Destroy( targetCopy );
			}

			var copyInfo = TextureInfo.RenderTarget( info.Width, info.Height, info.Format, name: "Sampled target" );
			copyInfo.Mips = mips;
			targetCopy = gpu.CreateTexture( copyInfo );
			SetLayout( targetCopy, ImageLayout.Undefined );
			owned.Add( targetCopy );
		}

		copyUsed = System.Diagnostics.Stopwatch.GetTimestamp();
		copyFrame = gpu.FrameNumber;
		Transition( Target, ImageLayout.CopySource );
		TransitionForWrite( targetCopy, ImageLayout.CopyDestination );
		if ( info.Samples > 1 ) List.ResolveTexture( Target, targetCopy );
		else
		{
			for ( int mip = 0; mip < (allMips ? mips : 1); mip++ ) List.CopyTexture( Target, targetCopy, mip, 1 );
		}

		Transition( targetCopy, ImageLayout.ShaderRead );
		return targetCopy;
	}

	/// <summary>After a draw: the attributes a copy of the target stood in for (<see cref="TargetCopy"/>) are the target again.</summary>
	bool Drawn( ShaderAttributes attributes, bool drawn )
	{
		if ( sampledTargets.Count == 0 ) return drawn;
		foreach ( var (name, view) in sampledTargets )
		{
			if ( view.IsValid ) attributes.Set( name, view );
			else attributes.Set( name, Target );
		}

		sampledTargets.Clear();
		return drawn;
	}

	/// <summary>
	/// Run a compute shader outside any rendering scope. Textures it binds as storage are put in
	/// <see cref="ImageLayout.General"/>, which it may both read and write, and those it only samples in
	/// <see cref="ImageLayout.ShaderRead"/>. A texture it's given a mip of (a view) is put in General too, with the mips it
	/// samples in ShaderRead for the dispatch, as sampled views are bound, and back in General after it (screen-space
	/// reflections read one mip of a texture and write another). Textures it reaches by bindless index carry their access and
	/// mips where they're set with <see cref="ShaderAttributes.SetBindless"/>, and go to the layout that access wants; once any
	/// is, other textures among the attributes are left alone. Without any, other textures among the attributes it can only
	/// reach by bindless index are guessed at: made readable where its shader samples bindless textures, writable (General)
	/// where it uses bindless storage textures, and left alone where it does neither.
	/// </summary>
	public bool Dispatch( ShaderFile shader, ShaderAttributes attributes, int x, int y, int z )
	{
		var variant = drawer.Variant( shader, attributes );
		if ( !PrepareDispatch( variant, attributes ) ) return false;
		drawer.BindlessSlots = bindlessSlots ??= SlotOf;
		var done = drawer.Dispatch( List, variant, attributes, x, y, z );
		drawer.BindlessSlots = null;
		EndDispatch();
		return done;
	}

	/// <summary>
	/// Whether the last <see cref="Dispatch"/> or <see cref="DispatchIndirect"/> that didn't run was skipped because its
	/// variant is still being made or compiled (<see cref="ShaderDrawer.VariantPending"/>): it runs once that's done.
	/// </summary>
	public bool DispatchPending => drawer.VariantPending;

	/// <summary>
	/// As <see cref="Dispatch"/>, over the thread groups <paramref name="arguments"/> holds at <paramref name="offset"/> bytes,
	/// written by an earlier pass (a barrier after that pass makes them visible, as native needs one).
	/// </summary>
	public bool DispatchIndirect( ShaderFile shader, ShaderAttributes attributes, BufferHandle arguments, long offset )
	{
		var variant = drawer.Variant( shader, attributes );
		if ( !PrepareDispatch( variant, attributes ) ) return false;
		drawer.BindlessSlots = bindlessSlots ??= SlotOf;
		var done = drawer.DispatchIndirect( List, variant, attributes, arguments, offset );
		drawer.BindlessSlots = null;
		EndDispatch();
		return done;
	}

	/// <summary>
	/// Before a dispatch: the textures it binds in the layouts their bindings want, and those it can reach by bindless index
	/// readable (or, where it uses bindless storage textures, writable). A texture among the attributes that it neither binds
	/// nor can reach through the bindless set is left as it is: the dispatch can't touch it.
	/// </summary>
	bool PrepareDispatch( ShaderVariant variant, ShaderAttributes attributes )
	{
		EndScope();
		if ( variant is null ) return true;
		if ( deferredChain.Chain.IsValid ) BuildDeferredChainFor( attributes, null, variant, null );

		// Textures it writes go to General, which it may also read; those it only samples to ShaderRead, as their
		// bindings expect. What each reads and writes by mip goes in the plan: a texture written in one mip and read in
		// another is in General with the read mips in ShaderRead for the dispatch
		foreach ( var resource in variant.ResourceSpan )
		{
			// By the id the drawer binds it by, hashing no name
			if ( resource.Kind is not (ShaderResourceKind.Texture or ShaderResourceKind.StorageTexture) || resource.Variable is not { } variable ) continue;
			var value = attributes.Get( variable.BindingId );

			// A mip: its texture in General, a sampled one's mip read for the dispatch
			if ( value is TextureViewHandle view && viewMips.TryGetValue( view, out var mip ) )
			{
				dispatchLayouts[mip.Texture] = ImageLayout.General;
				Plan( mip.Texture, resource.Kind == ShaderResourceKind.Texture ? 1UL << mip.Mip : 0, resource.Kind == ShaderResourceKind.StorageTexture ? 1UL << mip.Mip : 0 );
				continue;
			}

			if ( value is not TextureHandle texture ) continue;
			if ( resource.Kind == ShaderResourceKind.StorageTexture )
			{
				// Bound for storage: its mip 0 view
				dispatchLayouts[texture] = ImageLayout.General;
				Plan( texture, 0, 1 );
			}
			else
			{
				// Bound for sampling: its default view, every mip
				if ( dispatchLayouts.GetValueOrDefault( texture ) != ImageLayout.General ) dispatchLayouts[texture] = ImageLayout.ShaderRead;
				Plan( texture, AllMips( gpu.InfoOf( texture ).Mips ), 0 );
			}
		}

		// Textures it's told it reaches by bindless index, and how (ShaderAttributes.SetBindless): written mips in General,
		// sampled ones in ShaderRead, as their bindless descriptors name it, through a view of exactly those mips
		var declared = false;
		foreach ( var (name, value) in attributes.Values )
		{
			if ( value is not BindlessTexture bindless ) continue;
			declared = true;
			if ( !Declared( name, bindless ) )
			{
				dispatchLayouts.Clear();
				dispatchPlan.Clear();
				declaredTextures.Clear();
				return false;
			}

			declaredTextures.Add( bindless.Texture );

			var mips = gpu.InfoOf( bindless.Texture ).Mips;
			if ( bindless.Access == BindlessAccess.Storage )
			{
				dispatchLayouts[bindless.Texture] = ImageLayout.General;
				Plan( bindless.Texture, 0, bindless.Mask( mips ) );
			}
			else
			{
				if ( dispatchLayouts.GetValueOrDefault( bindless.Texture ) != ImageLayout.General ) dispatchLayouts[bindless.Texture] = ImageLayout.ShaderRead;
				Plan( bindless.Texture, bindless.Mask( mips ), 0 );
			}
		}

		// A texture read and written in the same mips can't be in both layouts: a dispatch that declares one of them by index is
		// refused before anything's recorded (one binding a texture by name both ways stays in General, as it always has).
		// Reads of the rest of a written texture are in ShaderRead for the dispatch, each mip once however many names read it
		foreach ( var (texture, (read, written)) in dispatchPlan )
		{
			if ( dispatchLayouts.GetValueOrDefault( texture ) != ImageLayout.General || read == 0 ) continue;
			if ( (read & written) != 0 && !declaredTextures.Contains( texture ) ) continue;
			if ( (read & written) != 0 )
			{
				Warn?.Invoke( $"Borealis.Gpu: a dispatch of {variant.Shader?.Name} reads and writes the same mips of '{gpu.InfoOf( texture ).Name}' (mips 0x{read & written:X}); it was skipped" );
				dispatchLayouts.Clear();
				dispatchPlan.Clear();
				sampledMasks.Clear();
				declaredTextures.Clear();
				return false;
			}

			sampledMasks.Add( (texture, read) );
		}

		dispatchPlan.Clear();
		declaredTextures.Clear();

		// Guess the role of an undeclared texture only when the shader uses a single bindless image array.
		// A sampled-array descriptor names ShaderRead; moving everything to General doesn't support both arrays.
		if ( !declared && (variant.UsesBindlessStorageTextures || variant.ReadsBindlessTextures) )
		{
			var reached = variant.UsesBindlessStorageTextures ? ImageLayout.General : ImageLayout.ShaderRead;
			foreach ( var (_, value) in attributes.Values )
			{
				if ( value is not TextureHandle texture || dispatchLayouts.ContainsKey( texture ) ) continue;
				if ( variant.UsesBindlessStorageTextures && variant.ReadsBindlessTextures )
				{
					dispatchLayouts.Clear();
					sampledMasks.Clear();
					var shader = variant.Shader?.Name;
					if ( warnedImplicitBindless.Add( shader ) ) Warn?.Invoke( $"Borealis.Gpu: '{shader}' uses both bindless image arrays; use ShaderAttributes.SetBindless to declare the texture's access. The dispatch was skipped." );
					return false;
				}
				dispatchLayouts.Add( texture, reached );
			}
		}

		foreach ( var (texture, layout) in dispatchLayouts )
		{
			Transition( texture, layout );
			if ( layout != ImageLayout.ShaderRead ) dispatched.Add( texture );
		}

		foreach ( var (texture, mask) in sampledMasks ) MaskBarriers( texture, mask, ImageLayout.General, ImageLayout.ShaderRead );
		dispatchLayouts.Clear();
		return true;
	}

	void Plan( TextureHandle texture, ulong read, ulong written )
	{
		var (r, w) = dispatchPlan.GetValueOrDefault( texture );
		dispatchPlan[texture] = (r | read, w | written);
	}

	static ulong AllMips( int mips ) => mips >= 64 ? ulong.MaxValue : (1UL << mips) - 1;

	/// <summary>
	/// Whether a bindless declaration can be dispatched: its mips are the texture's, and it has the slot its access reads,
	/// its own or a view's of exactly its mips (made here, kept until the texture's forgotten or the context released). Says
	/// why not, once a name.
	/// </summary>
	bool Declared( string name, BindlessTexture bindless )
	{
		var info = gpu.InfoOf( bindless.Texture );
		var storage = bindless.Access == BindlessAccess.Storage;
		string problem = null;
		if ( bindless.FirstMip >= info.Mips ) problem = $"starts at mip {bindless.FirstMip} of a texture of {info.Mips}";
		else if ( bindless.MipCount > info.Mips - bindless.FirstMip ) problem = $"names {bindless.MipCount} mips from mip {bindless.FirstMip} of a texture of {info.Mips}";
		else if ( storage && bindless.MipCount > 1 ) problem = "is written in more than one mip; a storage slot holds one";
		else if ( (info.Usage & (storage ? TextureUsage.Storage : TextureUsage.Sampled)) == 0 ) problem = $"isn't a {(storage ? "storage" : "sampled")} texture, so it has no slot to read";
		else if ( SlotOf( bindless ) < 0 ) problem = $"has no {(storage ? "storage" : "sampled")} slot for mips {bindless.FirstMip}{(bindless.MipCount > 1 ? $" to {bindless.FirstMip + bindless.MipCount - 1}" : bindless.MipCount == 0 && !storage ? " on" : "")}";
		if ( problem is null ) return true;
		if ( warnedDeclarations.Add( name ) ) Warn?.Invoke( $"Borealis.Gpu: bindless texture '{name}' ({info.Name}) {problem}; the dispatch was skipped" );
		return false;
	}

	/// <summary>
	/// The slot a declaration's shader constant reads (<see cref="ShaderDrawer.BindlessSlots"/>): the texture's own for the
	/// whole texture sampled or mip 0 written, else a view's of exactly the declared mips, resolved in this context each
	/// dispatch. An open range (mip count 0) stays open, so a streamed texture's view grows with it. -1 where there's none.
	/// </summary>
	int SlotOf( BindlessTexture bindless )
	{
		var storage = bindless.Access == BindlessAccess.Storage;
		if ( bindless.OwnSlot ) return storage ? gpu.StorageIndex( bindless.Texture ) : gpu.BindlessIndex( bindless.Texture );

		var key = new ViewRange( bindless.FirstMip, storage ? 1 : bindless.MipCount, storage ? ViewRole.Storage : ViewRole.Sampled );
		var views = ViewsOf( bindless.Texture );
		if ( !views.TryGetValue( key, out var view ) )
		{
			// A storage view of a cube's mip is its faces as a 2D array, as the texture's own storage view is
			var dimension = gpu.InfoOf( bindless.Texture ).Dimension;
			if ( storage ) dimension = dimension switch { TextureDimension.TextureCube or TextureDimension.TextureCubeArray => TextureDimension.Texture2DArray, _ => dimension };
			view = gpu.CreateBindlessView( bindless.Texture, new TextureViewInfo { Dimension = dimension, BaseMip = bindless.FirstMip, MipCount = storage ? 1 : bindless.MipCount }, storage );
			views[key] = view;
		}

		return storage ? gpu.StorageIndex( view ) : gpu.BindlessIndex( view );
	}

	// Textures a dispatch declares by index (bindless), whose read-and-written mips refuse it
	readonly HashSet<TextureHandle> declaredTextures = new();

	/// <summary>The mips a dispatch sampled back in General with the rest of their textures.</summary>
	void EndDispatch()
	{
		foreach ( var (texture, mask) in sampledMasks ) MaskBarriers( texture, mask, ImageLayout.ShaderRead, ImageLayout.General );
		sampledMasks.Clear();
	}

	// What a dispatch reads and writes of each texture, by mip mask; and the read mips of written textures, in ShaderRead
	// for the dispatch alone
	readonly Dictionary<TextureHandle, (ulong Read, ulong Written)> dispatchPlan = new();
	readonly List<(TextureHandle Texture, ulong Mask)> sampledMasks = new();

	// Names warned of once: a declaration that can't be dispatched
	readonly HashSet<string> warnedDeclarations = new();
	readonly HashSet<string> warnedImplicitBindless = new();

	// SlotOf, made once
	Func<BindlessTexture, int> bindlessSlots;

	/// <summary>One barrier per run of consecutive mips in <paramref name="mask"/>.</summary>
	void MaskBarriers( TextureHandle texture, ulong mask, ImageLayout from, ImageLayout to )
	{
		for ( int mip = 0; mask >> mip != 0; mip++ )
		{
			if ( (mask >> mip & 1) == 0 ) continue;
			var count = 0;
			while ( mip + count < 64 && (mask >> (mip + count) & 1) != 0 ) count++;
			List.Barrier( new TextureBarrier
			{
				Texture = texture,
				OldLayout = from,
				NewLayout = to,
				SourceStage = PipelineStage.AllCommands,
				SourceAccess = MemoryAccess.MemoryWrite,
				DestinationStage = PipelineStage.AllCommands,
				DestinationAccess = MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite,
				BaseMip = mip,
				MipCount = count,
				LayerCount = 0,
			} );
			mip += count;
		}
	}


	// Which texture and mip each mip view is of (MipView)
	readonly Dictionary<TextureViewHandle, (TextureHandle Texture, int Mip)> viewMips = new();

	readonly Dictionary<TextureHandle, ImageLayout> dispatchLayouts = new();

	// What dispatches left in General: a draw after them may sample them by bindless index (the terrain's normal map, baked
	// then drawn in one block), which no attribute shows, so they're readable before it
	readonly HashSet<TextureHandle> dispatched = new();

	/// <summary>
	/// Copy bytes into a buffer in order with the rest of the list: after everything before it (a draw before may still be
	/// reading what it overwrites: a sprite batch's, uploaded again for each view that draws it), visible to everything
	/// after it.
	/// </summary>
	public void UpdateBuffer( BufferHandle buffer, ReadOnlySpan<byte> data, long offset )
	{
		MemoryBarrier();
		List.UpdateBuffer( buffer, data, offset );
		MemoryBarrier();
	}

	/// <summary>
	/// Copy <paramref name="size"/> bytes between buffers in order with the rest of the list: after every write before it,
	/// visible to everything after it.
	/// </summary>
	public void CopyBuffer( BufferHandle source, long sourceOffset, BufferHandle destination, long destinationOffset, long size )
	{
		MemoryBarrier();
		List.CopyBuffer( source, sourceOffset, destination, destinationOffset, size );
		MemoryBarrier();
	}

	/// <summary>
	/// Fill <paramref name="size"/> bytes of a buffer from <paramref name="offset"/> (a multiple of 4) with a repeated 32-bit
	/// value, in order with the rest of the list as <see cref="CopyBuffer"/> is.
	/// </summary>
	public void FillBuffer( BufferHandle buffer, uint value, long offset, long size )
	{
		MemoryBarrier();
		List.FillBuffer( buffer, value, offset, size );
		MemoryBarrier();
	}

	/// <summary>
	/// Copy <paramref name="size"/> bytes of <paramref name="source"/> into the start of <paramref name="readback"/> (a
	/// <see cref="MemoryLocation.Readback"/> buffer) after every write before it, visible to the host once the list has finished.
	/// </summary>
	public void CopyToReadback( BufferHandle source, long offset, BufferHandle readback, long size )
	{
		MemoryBarrier();
		List.CopyBuffer( source, offset, readback, 0, size );
		List.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
	}

	/// <summary>
	/// Write timestamp <paramref name="index"/> of <paramref name="queries"/> once the work recorded so far reaches
	/// <paramref name="stage"/>, resetting <paramref name="reset"/> timestamps from it first (each is reset before it's
	/// written again).
	/// </summary>
	public void WriteTimestamp( TimestampQueries queries, int index, PipelineStage stage, int reset = 0 )
	{
		EndScope();
		if ( reset > 0 ) List.ResetTimestamps( queries, index, reset );
		List.WriteTimestamp( queries, index, stage );
	}

	/// <summary>Make every write so far visible to everything after it, keeping layouts (a UAV barrier).</summary>
	public void MemoryBarrier()
	{
		EndScope();
		List.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite );
	}

	/// <summary>
	/// Copy the target into a new texture with <paramref name="mips"/> mips and generate them with
	/// <paramref name="downsample"/> (<c>downsample_cs.shader</c>, method <paramref name="method"/>), as
	/// <c>Graphics.GrabFrameTexture</c> does. The copy is the viewport's size, read from its corner. It's left readable.
	/// </summary>
	public TextureHandle GrabFrame( int mips, ShaderFile downsample, int method, string name = null )
	{
		var info = gpu.InfoOf( Target );
		var width = (int)Viewport.Z;
		var height = (int)Viewport.W;
		var grab = CreateTarget( width, height, info.Format, mips, name ?? "Frame grab" );

		EndScope();
		Transition( Target, ImageLayout.CopySource );
		Transition( grab, ImageLayout.CopyDestination );
		List.Blit( Target, ((int)Viewport.X, (int)Viewport.Y, width, height), grab, (0, 0, width, height), Filter.Nearest );
		if ( mips > 1 ) GenerateMips( grab, downsample, method );
		Transition( grab, ImageLayout.ShaderRead );
		return grab;
	}

	// The attributes of this context's own passes (mips, the depth chain), emptied and reused for each: none overlaps another
	ShaderAttributes passAttributes;

	ShaderAttributes PassAttributes()
	{
		passAttributes ??= new ShaderAttributes();
		passAttributes.Clear();
		return passAttributes;
	}

	static readonly string[] MipNames = ["Mip0", "Mip1", "Mip2", "Mip3", "Mip4", "Mip5", "Mip6"];

	// downsample_cs's D_DOWNSAMPLE_METHOD for the GGX kernel (Graphics.DownsampleMethod.GGX)
	const int GgxMethod = 6;

	/// <summary>
	/// Fill mips 1 and down of <paramref name="texture"/> from mip 0 with <c>downsample_cs.shader</c>, one dispatch per mip,
	/// as <c>Graphics.GenerateMipMaps</c> does for its gaussian methods (<paramref name="method"/> is
	/// <c>D_DOWNSAMPLE_METHOD</c>: 1 gaussian blur, 2 gaussian with a transparent border). Mips before
	/// <paramref name="initialMip"/> are kept. The texture ends readable. Each mip turns readable once, just before the
	/// dispatch that reads it, waiting only for the dispatch that wrote it (the first for anything), and stays so: no
	/// barrier back after each dispatch, which left the
	/// GPU idle between the small mips' dispatches. A texture of more than one layer (whose barriers here take its first) goes
	/// back to General after each dispatch as before, and is made readable whole at the end.
	/// </summary>
	public void GenerateMips( TextureHandle texture, ShaderFile downsample, int method, int initialMip = 0 )
	{
		var info = gpu.InfoOf( texture );
		EndScope();
		Transition( texture, ImageLayout.General );

		var attributes = PassAttributes();
		attributes.SetCombo( "D_DOWNSAMPLE_METHOD", method );
		var next = initialMip;
		var once = info.Dimension == TextureDimension.Texture2D && info.Layers <= 1;
		for ( int i = initialMip; i < info.Mips - 1; i++ )
		{
			int width = Math.Max( info.Width >> (i + 1), 1 ), height = Math.Max( info.Height >> (i + 1), 1 );

			// Mip i was written in General: by anything before for the first, else by the last dispatch; now it's read
			var first = i == initialMip;
			List.Barrier( new TextureBarrier
			{
				Texture = texture,
				OldLayout = ImageLayout.General,
				NewLayout = ImageLayout.ShaderRead,
				SourceStage = first ? PipelineStage.AllCommands : PipelineStage.ComputeShader,
				SourceAccess = first ? MemoryAccess.MemoryWrite : MemoryAccess.ShaderWrite,
				DestinationStage = PipelineStage.ComputeShader,
				DestinationAccess = MemoryAccess.ShaderRead,
				BaseMip = i,
				MipCount = 1,
				LayerCount = 1,
			} );
			next = i + 1;

			attributes.Set( "MipLevel0", MipView( texture, i ) );
			attributes.Set( "MipLevel1", MipView( texture, i + 1 ) );
			attributes.Set( "TextureSize", width, height );
			attributes.Set( "InvTextureSize", 1f / width, 1f / height );
			// GGX's 8x8 groups each write a 16x16 tile, so a thread stands for 2x2 texels of the mip
			int threadsX = method == GgxMethod ? (width + 1) / 2 : width, threadsY = method == GgxMethod ? (height + 1) / 2 : height;
			if ( !drawer.Dispatch( List, downsample, attributes, threadsX, threadsY, 1 ) ) throw new InvalidOperationException( $"{downsample.Name} didn't dispatch" );
			if ( once ) continue;

			// Put mip i back in General so the whole texture is in one layout again
			List.Barrier( new TextureBarrier
			{
				Texture = texture,
				OldLayout = ImageLayout.ShaderRead,
				NewLayout = ImageLayout.General,
				SourceStage = PipelineStage.ComputeShader,
				SourceAccess = MemoryAccess.ShaderRead,
				DestinationStage = PipelineStage.AllCommands,
				DestinationAccess = MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite,
				BaseMip = i,
				MipCount = 1,
				LayerCount = 1,
			} );
		}

		if ( !once )
		{
			Transition( texture, ImageLayout.ShaderRead );
			return;
		}

		// Every mip readable by whatever reads the texture after, once everything above is done: those read above are in
		// ShaderRead already but visible to this chain's dispatches only; the rest (before the first, the last written and
		// any left as they were) are still in General
		if ( initialMip > 0 ) MipsReadable( texture, 0, initialMip, ImageLayout.General );
		MipsReadable( texture, initialMip, next - initialMip, ImageLayout.ShaderRead );
		MipsReadable( texture, next, info.Mips - next, ImageLayout.General );
		SetLayout( texture, ImageLayout.ShaderRead );
	}

	/// <summary>
	/// <paramref name="count"/> mips from <paramref name="baseMip"/>, in <paramref name="from"/>, readable in ShaderRead by
	/// anything after what wrote them.
	/// </summary>
	void MipsReadable( TextureHandle texture, int baseMip, int count, ImageLayout from )
	{
		if ( count <= 0 ) return;
		List.Barrier( new TextureBarrier
		{
			Texture = texture,
			OldLayout = from,
			NewLayout = ImageLayout.ShaderRead,
			SourceStage = PipelineStage.AllCommands,
			SourceAccess = MemoryAccess.MemoryWrite,
			DestinationStage = PipelineStage.AllCommands,
			DestinationAccess = MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite,
			BaseMip = baseMip,
			MipCount = count,
			LayerCount = 1,
		} );
	}

	/// <summary>
	/// Fill the mips after <paramref name="initialMip"/> with <c>downsample_spd</c> (<paramref name="method"/> is
	/// <c>D_DOWNSAMPLE_METHOD</c>: box, max, min or min and max), up to six mips a dispatch. The texture ends readable.
	/// </summary>
	public void DownsampleSpd( TextureHandle texture, ShaderFile spd, int method, int initialMip = 0 )
	{
		var info = gpu.InfoOf( texture );
		EndScope();
		Transition( texture, ImageLayout.General );

		var attributes = PassAttributes();
		attributes.SetCombo( "D_DOWNSAMPLE_METHOD", method );
		attributes.SetCombo( "D_FUSED_DEPTH", 0 );
		var lastMip = info.Mips - 1;
		var shortMip = System.Numerics.BitOperations.Log2( (uint)Math.Min( info.Width, info.Height ) );
		for ( int source = initialMip; source < lastMip; )
		{
			int width = Math.Max( info.Width >> source, 1 ), height = Math.Max( info.Height >> source, 1 );
			// Restart where one dimension reaches 1: an odd edge discarded by an earlier reduction must not feed the tail.
			var mipCount = Math.Min( (source < shortMip ? Math.Min( lastMip, shortMip ) : lastMip) - source, 6 );

			// The source mip is read, the rest written; mips past the count are never written, so the last one fills them
			List.Barrier( MipBarrier( texture, source, ImageLayout.General, ImageLayout.ShaderRead ) );
			attributes.Set( "Mip0", MipView( texture, source ) );
			for ( int i = 1; i <= 6; i++ ) attributes.Set( MipNames[i], MipView( texture, source + Math.Min( i, mipCount ) ) );
			attributes.Set( "SourceSize", width, height );
			attributes.Set( "MipCount", mipCount );
			var (x, y) = SharedPasses.SpdDispatch( width, height );
			if ( !drawer.Dispatch( List, spd, attributes, x, y, 1 ) ) throw new InvalidOperationException( $"{spd.Name} didn't dispatch" );

			List.Barrier( MipBarrier( texture, source, ImageLayout.ShaderRead, ImageLayout.General ) );
			source += mipCount;
		}

		MemoryBarrier();
		Transition( texture, ImageLayout.ShaderRead );
	}

	/// <summary>
	/// Build a view's depth chain (<c>DepthChainDownsample</c>, which <c>Depth::Get</c> reads) from
	/// <paramref name="depth"/> into <paramref name="chain"/>, an RG32F storage texture of the depth's size with mips:
	/// min and max of the depth, resolved into the first mip by the first dispatch of <c>downsample_spd</c> and reduced into
	/// the rest, as Borealis's depth chain layer builds it on Source 2. Both end readable.
	/// </summary>
	public void BuildDepthChain( TextureHandle depth, TextureHandle chain, ShaderFile spd )
	{
		// One asked for earlier is built first, from the depth as it was then
		if ( deferredChain.Chain.IsValid && deferredChain.Chain != chain ) BuildDeferredChain();
		else deferredChain = default;

		var info = gpu.InfoOf( chain );
		EndScope();
		Transition( depth, ImageLayout.ShaderRead );
		Transition( chain, ImageLayout.General );

		var attributes = PassAttributes();
		attributes.SetCombo( "D_DOWNSAMPLE_METHOD", SharedPasses.MinMax );
		// A multisampled depth gives its first sample, as native's depth resolve does
		attributes.SetCombo( "D_MSAA", gpu.InfoOf( depth ).Samples > 1 ? 1 : 0 );
		attributes.Set( "SourceDepth", depth );
		var fused = true;
		var lastMip = SharedPasses.LastSpdMip( info.Width, info.Height, info.Mips );
		for ( int source = 0; source < lastMip; )
		{
			var (width, height, mipCount) = SharedPasses.SpdBatch( info.Width, info.Height, source, lastMip );
			attributes.SetCombo( "D_FUSED_DEPTH", fused ? 1 : 0 );
			if ( fused ) attributes.Set( "Mip0Out", MipView( chain, source ) );
			else List.Barrier( MipBarrier( chain, source, ImageLayout.General, ImageLayout.ShaderRead ) );
			for ( int i = fused ? 1 : 0; i <= SharedPasses.MipsPerSpdBatch; i++ ) attributes.Set( MipNames[i], MipView( chain, source + Math.Min( i, mipCount ) ) );
			attributes.Set( "SourceSize", width, height );
			attributes.Set( "MipCount", mipCount );
			var (x, y) = SharedPasses.SpdDispatch( width, height );
			if ( !drawer.Dispatch( List, spd, attributes, x, y, 1 ) ) throw new InvalidOperationException( $"{spd.Name} didn't dispatch" );

			if ( !fused ) List.Barrier( MipBarrier( chain, source, ImageLayout.ShaderRead, ImageLayout.General ) );
			MemoryBarrier();
			source += mipCount;
			fused = false;
		}

		Transition( chain, ImageLayout.ShaderRead );
	}

	/// <summary>
	/// <see cref="BuildDepthChain"/>, but only once something in this list needs it: before the first draw or dispatch whose
	/// shader reads <paramref name="chain"/> (by any attribute name; a surface's draw, whose reads aren't known, counts),
	/// before anything writes <paramref name="depth"/>, or before another chain is built. A list that never reads it doesn't
	/// build it: a camera's stages after the scene mostly don't. The chain is the same as built at once.
	/// </summary>
	public void DeferDepthChain( TextureHandle depth, TextureHandle chain, ShaderFile spd )
	{
		if ( deferredChain.Chain.IsValid && deferredChain.Chain != chain ) BuildDeferredChain();
		deferredChain = (depth, chain, spd);
	}

	// A chain DeferDepthChain asked for and not built yet
	(TextureHandle Depth, TextureHandle Chain, ShaderFile Spd) deferredChain;

	/// <summary>Whether a chain was deferred and not yet built, for the tests.</summary>
	public bool DepthChainDeferred => deferredChain.Chain.IsValid;

	void BuildDeferredChain()
	{
		var (depth, chain, spd) = deferredChain;
		deferredChain = default;
		if ( chain.IsValid ) BuildDepthChain( depth, chain, spd );
	}

	/// <summary>
	/// Build the deferred chain if a draw or dispatch with <paramref name="attributes"/> reads it: its variant (<paramref name="variant"/>,
	/// else <paramref name="shader"/>'s) binds it, or with neither known (a surface's draw), the attributes hold it.
	/// </summary>
	void BuildDeferredChainFor( ShaderAttributes attributes, ShaderFile shader, ShaderVariant variant, string mode )
	{
		foreach ( var (id, value) in attributes.Textures )
		{
			if ( value is not TextureHandle texture || texture != deferredChain.Chain ) continue;
			if ( (variant is not null || shader is not null) && Kind( variant ?? drawer.Variant( shader, attributes, mode ), id ) is null ) continue;
			BuildDeferredChain();
			return;
		}
	}

	static TextureBarrier MipBarrier( TextureHandle texture, int mip, ImageLayout from, ImageLayout to ) => new()
	{
		Texture = texture,
		OldLayout = from,
		NewLayout = to,
		SourceStage = PipelineStage.AllCommands,
		SourceAccess = MemoryAccess.MemoryWrite,
		DestinationStage = PipelineStage.AllCommands,
		DestinationAccess = MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite,
		BaseMip = mip,
		MipCount = 1,
		LayerCount = 1,
	};

	/// <summary>
	/// Copy mip <paramref name="mip"/> of <paramref name="source"/> into the same mip of <paramref name="destination"/>, the
	/// same size and format, as <c>Graphics.CopyTexture</c> does. Both are left in the copy's layouts, tracked.
	/// </summary>
	public void CopyTexture( TextureHandle source, TextureHandle destination, int mip = 0 )
	{
		EndScope();
		Transition( source, ImageLayout.CopySource );
		TransitionForWrite( destination, ImageLayout.CopyDestination );
		List.CopyTexture( source, destination, mip, 1 );
	}

	/// <summary>
	/// Copy mip <paramref name="sourceMip"/>, layer <paramref name="sourceLayer"/> of <paramref name="source"/> into mip
	/// <paramref name="destinationMip"/>, layer <paramref name="destinationLayer"/> of <paramref name="destination"/>, the
	/// same size and format there, as <c>Graphics.CopyTexture</c> does between mips and slices. Both are left in the copy's
	/// layouts, tracked.
	/// </summary>
	public void CopyTexture( TextureHandle source, int sourceMip, int sourceLayer, TextureHandle destination, int destinationMip, int destinationLayer )
	{
		EndScope();
		Transition( source, ImageLayout.CopySource );
		TransitionForWrite( destination, ImageLayout.CopyDestination );
		List.CopyTextureSubresource( source, sourceMip, sourceLayer, destination, destinationMip, destinationLayer );
	}

	/// <summary>
	/// Copy the viewport's part of the bound depth into <paramref name="destination"/> from its corner, as
	/// <c>Graphics.GrabDepthTexture</c> resolves the depth into a texture of its own. Both have the same format; multisampled
	/// depth into a single-sampled texture at least its size is resolved whole (sample zero, the viewport aside). False
	/// otherwise, and nothing is copied.
	/// </summary>
	public bool CopyDepth( TextureHandle destination )
	{
		if ( !Depth.IsValid ) throw new InvalidOperationException( "No depth is bound." );
		return CopyDepth( Depth, destination, Viewport );
	}

	/// <summary>
	/// As <see cref="CopyDepth(TextureHandle)"/>, from <paramref name="source"/>'s <paramref name="region"/> (x, y, width,
	/// height) rather than the bound depth's viewport: a depth that isn't bound, such as a finished frame's under what draws
	/// over its output.
	/// </summary>
	public bool CopyDepth( TextureHandle source, TextureHandle destination, Num.Vector4 region )
	{
		var from = gpu.InfoOf( source );
		var to = gpu.InfoOf( destination );
		if ( from.Format != to.Format ) return false;

		// Multisampled into one sample: resolved as a scope on the depth ends (sample zero), the whole of it
		if ( from.Samples > 1 && to.Samples <= 1 )
		{
			if ( to.Width < from.Width || to.Height < from.Height ) return false;
			EndScope();
			Transition( source, ImageLayout.DepthTarget );
			TransitionForWrite( destination, ImageLayout.DepthTarget );
			List.BeginRendering( [], new DepthTarget { Texture = source, Load = LoadOp.Load, Store = StoreOp.Store, ResolveTarget = destination } );
			List.EndRendering();
			return true;
		}

		if ( from.Samples != to.Samples ) return false;

		int x = (int)region.X, y = (int)region.Y;
		var width = Math.Min( (int)region.Z, Math.Min( from.Width - x, to.Width ) );
		var height = Math.Min( (int)region.W, Math.Min( from.Height - y, to.Height ) );
		EndScope();
		Transition( source, ImageLayout.CopySource );
		TransitionForWrite( destination, ImageLayout.CopyDestination );
		List.CopyTextureRegion( source, destination, x, y, 0, 0, width, height );
		return true;
	}

	/// <summary>A single mip of a texture as a view, made once, for binding one mip (sampled or as storage).</summary>
	public TextureViewHandle View( TextureHandle texture, int mip ) => MipView( texture, mip );

	/// <summary>
	/// Copy <paramref name="texture"/>'s mip 0 into <paramref name="readback"/> (a <see cref="MemoryLocation.Readback"/>
	/// buffer) and make it visible to the host once the list has finished.
	/// </summary>
	public void CopyToBuffer( TextureHandle texture, BufferHandle readback ) => CopyToBuffer( texture, readback, 0 );

	/// <summary>As <see cref="CopyToBuffer(TextureHandle, BufferHandle)"/>, for one mip.</summary>
	public void CopyToBuffer( TextureHandle texture, BufferHandle readback, int mip ) => CopyToBuffer( texture, readback, mip, 0 );

	/// <summary>As <see cref="CopyToBuffer(TextureHandle, BufferHandle)"/>, for one mip of one array layer.</summary>
	public void CopyToBuffer( TextureHandle texture, BufferHandle readback, int mip, int layer )
	{
		EndScope();
		Transition( texture, ImageLayout.CopySource );
		List.CopyTextureToBuffer( texture, mip, layer, readback );
		List.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
	}

	/// <summary>Close any open rendering scope; call before submitting the list.</summary>
	public void Finish() => EndScope();

	/// <summary>
	/// Copy mip 0 of <paramref name="source"/> over the whole of a swap chain image just acquired (its contents are
	/// undefined), converting the format if they differ, and leave the image ready to present. The image isn't tracked
	/// after this.
	/// </summary>
	public void CopyToPresent( TextureHandle source, TextureHandle image )
	{
		var from = gpu.InfoOf( source );
		var to = gpu.InfoOf( image );
		EndScope();
		Transition( source, ImageLayout.CopySource );
		SetLayout( image, ImageLayout.Undefined );
		Transition( image, ImageLayout.CopyDestination );
		List.Blit( source, (0, 0, Math.Min( from.Width, to.Width ), Math.Min( from.Height, to.Height )), image, (0, 0, Math.Min( from.Width, to.Width ), Math.Min( from.Height, to.Height )), Filter.Nearest );
		Transition( image, ImageLayout.Present );
		layouts.Remove( image );
	}

	/// <summary>
	/// Close any open rendering scope and leave every texture readable, as a block's last commands: later lists can then
	/// sample what this one drew by bindless index, which no layout tracking sees.
	/// </summary>
	public void FinishReadable()
	{
		// Nothing in the block read a deferred chain: it isn't built
		deferredChain = default;
		EndScope();
		// Readable is the implicit layout; Transition only removes the entry being visited.
		foreach ( var texture in layouts.Keys ) Transition( texture, ImageLayout.ShaderRead );
	}

	/// <summary>Destroy the textures this context created.</summary>
	public void Release()
	{
		foreach ( var views in viewsByTexture.Values )
			foreach ( var view in views.Values ) gpu.TryDestroy( view );
		viewsByTexture.Clear();
		foreach ( var texture in owned ) gpu.Destroy( texture );
		if ( quadIndices.IsValid ) gpu.Destroy( quadIndices );
		if ( identityTransform.IsValid ) gpu.Destroy( identityTransform );
		viewMips.Clear();
		owned.Clear();
		resolvedTarget = targetCopy = default;
		quadIndices = default;
		identityTransform = default;
		Array.Clear( readableSets );
		namedModes.Clear();
		layouts.Clear();
	}

	/// <summary>Gives <paramref name="attributes"/> the identity transform unless they set one, as every draw does, so drawing doesn't change a kept set.</summary>
	public void EnsureTransform( ShaderAttributes attributes )
	{
		if ( attributes.Get( TransformBufferId ) is null ) attributes.Set( TransformBufferName, IdentityTransform() );
	}

	BufferHandle identityTransform;
	const string TransformBufferName = "g_TransformBuffer";
	static readonly int TransformBufferId = AttributeIds.Of( TransformBufferName );

	/// <summary>
	/// One <c>TransformBufferData_t</c> holding the identity (a 3x4 matrix, alpha 1, white tint): the transform a shader that
	/// reads <c>g_TransformBuffer</c> (gizmo lines, tool wireframes) draws CPU vertices with when the draw doesn't set one,
	/// as native's <c>Graphics.Draw</c> does.
	/// </summary>
	BufferHandle IdentityTransform()
	{
		if ( identityTransform.IsValid ) return identityTransform;
		identityTransform = gpu.CreateBuffer( new BufferInfo { Size = 64, Usage = BufferUsage.Storage } );
		gpu.WriteBuffer<uint>( identityTransform,
		[
			BitConverter.SingleToUInt32Bits( 1 ), 0, 0, 0,
			0, BitConverter.SingleToUInt32Bits( 1 ), 0, 0,
			0, 0, BitConverter.SingleToUInt32Bits( 1 ), 0,
			BitConverter.SingleToUInt32Bits( 1 ), 0xFFFFFF, 0, 0,
		] );
		return identityTransform;
	}

	TextureViewHandle MipView( TextureHandle texture, int mip )
	{
		var views = ViewsOf( texture );
		var key = new ViewRange( mip, 1, ViewRole.Mip );
		if ( views.TryGetValue( key, out var view ) ) return view;
		view = gpu.CreateView( texture, new TextureViewInfo { Dimension = TextureDimension.Texture2D, BaseMip = mip, MipCount = 1, LayerCount = 1 } );
		views[key] = view;
		viewMips[view] = (texture, mip);
		return view;
	}

	Dictionary<ViewRange, TextureViewHandle> ViewsOf( TextureHandle texture )
	{
		ref var views = ref CollectionsMarshal.GetValueRefOrAddDefault( viewsByTexture, texture, out _ );
		return views ??= new();
	}

	/// <summary>
	/// Whether <see cref="LastDrawUsesDepth"/> notes the selected shader's depth state even when no depth target is bound.
	/// </summary>
	public bool NotesDepthUse;

	/// <summary>
	/// Whether the last draw's render state tests or writes depth, with depth bound (or <see cref="NotesDepthUse"/>); false
	/// for one without depth bound whose variant wasn't looked up.
	/// </summary>
	public bool LastDrawUsesDepth { get; private set; }

	/// <summary>
	/// Make every texture a draw samples readable, then open a scope on the target - with the bound depth/stencil when the
	/// shader tests or writes it (writable when it writes depth or stencil), read-only when it only tests; always with it when
	/// it's bound alone. Returns the depth format the draw's pipeline needs.
	/// </summary>
	Format BeginScope( ShaderFile shader, ShaderAttributes attributes, string mode, out ShaderVariant variant )
	{
		if ( !Target.IsValid && !Depth.IsValid ) throw new InvalidOperationException( "No target is bound." );
		sampledTargets.Clear();

		variant = drawer.Variant( shader, attributes, mode );
		var uses = (Depth.IsValid || NotesDepthUse) && variant?.State is { } used && (used.DepthTest || used.DepthWrite);
		LastDrawUsesDepth = uses;
		var depth = DepthUse.None;
		if ( Depth.IsValid && variant?.State is { } state )
		{
			var stencil = depthFormat.HasStencil() && state.StencilTest;
			var writesStencil = stencil && state.StencilWriteMask != 0 && (WritesStencil( state.StencilFront ) || WritesStencil( state.StencilBack ));
			if ( state.DepthWrite || writesStencil ) depth = DepthUse.Write;
			else if ( state.DepthTest || stencil ) depth = DepthUse.ReadOnly;
		}
		return BeginScope( depth, attributes, shader, mode, variant );
	}

	static bool WritesStencil( in StencilFace face ) => face.Fail != StencilOp.Keep || face.Pass != StencilOp.Keep || face.DepthFail != StencilOp.Keep;

	/// <summary>
	/// A surface draw's scope: depth as its render state uses it
	/// (written into depth alone), and a target among the attributes taken as unread, since surfaces read the view's
	/// colour and depth through the view set.
	/// </summary>
	Format BeginScope( SurfaceMaterial material, ShaderAttributes attributes )
	{
		if ( !Target.IsValid && !Depth.IsValid ) throw new InvalidOperationException( "No target is bound." );
		var state = material.RenderState;
		LastDrawUsesDepth = state.DepthTest || state.DepthWrite;
		var depth = !Depth.IsValid ? DepthUse.None : !Target.IsValid ? DepthUse.Write : state.DepthTest || state.DepthWrite ? (state.DepthWrite ? DepthUse.Write : DepthUse.ReadOnly) : DepthUse.None;
		return BeginScope( depth, attributes, null, null, null );
	}

	// A draw samples a copy of its colour target; it can sample the depth attachment directly when it's read-only.
	Format BeginScope( DepthUse depth, ShaderAttributes attributes, ShaderFile shader, string mode, ShaderVariant variant )
	{
		if ( deferredChain.Chain.IsValid ) BuildDeferredChainFor( attributes, shader, variant, mode );
		if ( !Depth.IsValid ) depth = DepthUse.None;
		else if ( depth == DepthUse.None && !Target.IsValid ) depth = DepthUse.ReadOnly;
		if ( Depth.IsValid && depthFormat.HasStencil() )
		{
			if ( drawer.OverlayStencil == OverlayStencil.Write ) depth = DepthUse.Write;
			else if ( drawer.OverlayStencil == OverlayStencil.Test && depth == DepthUse.None ) depth = DepthUse.ReadOnly;
		}

		if ( dispatched.Count > 0 ) ReadableAfterDispatches( attributes );

		var samplesDepth = false;
		ulong targetMips = 0, depthMips = 0, targetStorageMips = 0;
		var stamp = attributes.TextureStamp;
		var known = false;
		for ( int i = 0; i < ReadableKept && !known; i++ )
		{
			ref readonly var cached = ref readableSets[i];
			known = cached.Attributes == attributes && cached.Variant == variant && cached.Stamp == stamp && cached.Epoch == layoutEpoch;
		}
		if ( !known )
		{
			var targets = false;
			foreach ( var (id, value) in attributes.Textures )
			{
				// A texture, or a mip view of one (whose layout is the caller's unless it's of an attachment)
				TextureHandle texture;
				TextureViewHandle view = default;
				var mip = 0;
				if ( value is TextureHandle handle ) texture = handle;
				else if ( value is TextureViewHandle mipView && viewMips.TryGetValue( mipView, out var of ) ) (texture, mip, view) = (of.Texture, of.Mip, mipView);
				else continue;

				// How the shader binds it: sampled or as a storage image (none for a surface, which reads no targets)
				var kind = Kind( variant, id );
				var storage = kind == ShaderResourceKind.StorageTexture;
				if ( texture == Target || texture == Depth )
				{
					targets = true;
					if ( kind is null ) continue;
					var attached = texture == Target || depth != DepthUse.None;

					// A storage image of an attachment: another mip of the colour target in General while the scope is open;
					// the mip drawn into, or the depth drawn with, can't be written beside the draw
					if ( storage && attached )
					{
						if ( texture == Target && mip > 0 && mip < 64 )
						{
							targetStorageMips |= 1UL << mip;
							continue;
						}

						throw new InvalidOperationException( $"{AttributeIds.NameOf( id )} writes a target being drawn to." );
					}

					// Another mip than the one drawn to is sampled in place, in ShaderRead while the scope is open
					if ( mip > 0 && mip < 64 && attached )
					{
						if ( texture == Target ) targetMips |= 1UL << mip;
						else depthMips |= 1UL << mip;
						continue;
					}

					// A draw sampling its own target (feedback effect) reads a copy of it from before the draw, of the mip
					// it samples
					if ( texture == Target )
					{
						sampledTargets.Add( (AttributeIds.NameOf( id ), view) );
						continue;
					}

					if ( depth == DepthUse.Write ) throw new InvalidOperationException( $"{AttributeIds.NameOf( id )} samples a target being drawn to." );
					if ( depth == DepthUse.ReadOnly )
					{
						samplesDepth = true;
						continue;
					}
				}

				// A storage image goes to General, where its descriptor has it; and isn't kept readable
				var wanted = storage ? ImageLayout.General : ImageLayout.ShaderRead;
				targets |= storage;
				if ( Layout( texture ) == wanted ) continue;
				EndScope();
				Transition( texture, wanted );
			}

			if ( !targets )
			{
				readableSets[readableNext++ % ReadableKept] = (attributes, variant, stamp, layoutEpoch);
			}
		}

		// Each in the shape it was bound in: the whole copy for the whole target, the copy's mip 0 view (the same format)
		// for a mip 0 view
		if ( sampledTargets.Count > 0 )
		{
			var whole = false;
			foreach ( var (_, view) in sampledTargets ) whole |= !view.IsValid;
			var copy = TargetCopy( whole );
			foreach ( var (name, view) in sampledTargets )
			{
				if ( view.IsValid ) attributes.Set( name, MipView( copy, 0 ) );
				else attributes.Set( name, copy );
			}
		}

		// A depth-writing scope also takes depth-test-only draws unless they sample the attachment; a scope takes draws
		// sampling only the attachments' mips it has readable
		var mipsReadable = (targetMips & ~scopeTargetMips) == 0 && (depthMips & ~scopeDepthMips) == 0 && (targetStorageMips & ~scopeTargetStorageMips) == 0;
		if ( rendering && mipsReadable && (scopeDepth == depth || scopeDepth == DepthUse.Write && depth == DepthUse.ReadOnly && !samplesDepth) ) return depth == DepthUse.None ? Format.Unknown : depthFormat;
		EndScope();

		var depthTarget = default( DepthTarget );
		if ( depth != DepthUse.None )
		{
			// A scope loads what the scope before it stored: a written depth waits for it even in the same layout (a
			// read-only one stores nothing, and one after a written one changes layout)
			var layout = depth == DepthUse.Write ? ImageLayout.DepthTarget : ImageLayout.DepthReadOnly;
			if ( depth == DepthUse.Write ) TransitionForWrite( Depth, layout );
			else Transition( Depth, layout );
			MaskBarriers( Depth, depthMips, layout, ImageLayout.ShaderRead );
			depthTarget = new DepthTarget { Texture = Depth, Layer = DepthSlice, Load = LoadOp.Load, Store = depth == DepthUse.ReadOnly ? StoreOp.None : StoreOp.Store, ReadOnly = depth == DepthUse.ReadOnly };
		}

		scopeDepthMips = depthMips;
		scopeTargetMips = targetMips;
		scopeTargetStorageMips = targetStorageMips;
		if ( Target.IsValid )
		{
			// The colour too, loaded after the last scope's store to it (a split scope's stays in ColorTarget)
			TransitionForWrite( Target, ImageLayout.ColorTarget );
			MaskBarriers( Target, targetMips, ImageLayout.ColorTarget, ImageLayout.ShaderRead );
			MaskBarriers( Target, targetStorageMips, ImageLayout.ColorTarget, ImageLayout.General );
			List.BeginRendering( [new ColorTarget { Texture = Target, Load = LoadOp.Load, Store = StoreOp.Store, Srgb = SrgbWrite }], depthTarget );
		}
		else List.BeginRendering( [], depthTarget );
		rendering = true;
		scopeDepth = depth;
		return depth == DepthUse.None ? Format.Unknown : depthFormat;
	}

	/// <summary>
	/// Before a draw: what dispatches wrote goes to <see cref="ImageLayout.ShaderRead"/>, as a bindless descriptor samples it,
	/// except what the draw binds itself (its attributes' textures take the layouts their bindings want).
	/// </summary>
	void ReadableAfterDispatches( ShaderAttributes attributes )
	{
		foreach ( var texture in dispatched )
		{
			if ( Layout( texture ) == ImageLayout.ShaderRead || Binds( attributes, texture ) ) continue;
			EndScope();
			Transition( texture, ImageLayout.ShaderRead );
		}

		dispatched.Clear();
	}

	static bool Binds( ShaderAttributes attributes, TextureHandle texture )
	{
		foreach ( var (_, value) in attributes.Textures )
		{
			if ( value is TextureHandle bound && bound == texture ) return true;
		}

		return false;
	}

	/// <summary>How a variant binds a texture attribute: sampled, as storage, or not at all.</summary>
	static ShaderResourceKind? Kind( ShaderVariant variant, int id )
	{
		if ( variant is null ) return null;
		var plan = texturePlans.GetValue( variant, static v =>
		{
			var built = new Dictionary<int, ShaderResourceKind>();
			foreach ( var resource in v.ResourceSpan )
			{
				if ( resource.Kind is ShaderResourceKind.Texture or ShaderResourceKind.StorageTexture )
					built.TryAdd( AttributeIds.Of( resource.Name ), resource.Kind );
			}
			return built;
		} );
		return plan.TryGetValue( id, out var kind ) ? kind : null;
	}

	void EndScope()
	{
		if ( !rendering ) return;
		List.EndRendering();
		rendering = false;

		// The attachments' mips sampled in place go back to their textures' tracked layouts
		if ( scopeTargetMips != 0 ) MaskBarriers( Target, scopeTargetMips, ImageLayout.ShaderRead, ImageLayout.ColorTarget );
		if ( scopeTargetStorageMips != 0 ) MaskBarriers( Target, scopeTargetStorageMips, ImageLayout.General, ImageLayout.ColorTarget );
		if ( scopeDepthMips != 0 ) MaskBarriers( Depth, scopeDepthMips, ImageLayout.ShaderRead, scopeDepth == DepthUse.Write ? ImageLayout.DepthTarget : ImageLayout.DepthReadOnly );
		scopeTargetMips = scopeDepthMips = scopeTargetStorageMips = 0;
	}

	ImageLayout Layout( TextureHandle texture ) => layouts.TryGetValue( texture, out var layout ) ? layout : ImageLayout.ShaderRead;

	void SetLayout( TextureHandle texture, ImageLayout layout )
	{
		if ( layout == ImageLayout.ShaderRead ) layouts.Remove( texture );
		else
		{
			layouts[texture] = layout;
			layoutEpoch++;
		}
	}

	/// <summary>
	/// <see cref="Transition"/> for a write: one already in <paramref name="layout"/> still waits for what wrote it last, as
	/// two clears in a row must.
	/// </summary>
	void TransitionForWrite( TextureHandle texture, ImageLayout layout )
	{
		if ( deferredChain.Chain.IsValid && (texture == deferredChain.Depth || texture == deferredChain.Chain) ) BuildDeferredChain();
		if ( Layout( texture ) != layout )
		{
			Transition( texture, layout );
			return;
		}

		List.Barrier( new TextureBarrier
		{
			Texture = texture,
			OldLayout = layout,
			NewLayout = layout,
			SourceStage = PipelineStage.AllCommands,
			SourceAccess = MemoryAccess.MemoryWrite,
			DestinationStage = PipelineStage.AllCommands,
			DestinationAccess = MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite,
			MipCount = 0,
			LayerCount = 0,
		} );
	}

	/// <summary>Move a whole texture to <paramref name="layout"/>, conservatively ordered after everything before it.</summary>
	void Transition( TextureHandle texture, ImageLayout layout )
	{
		// A deferred chain before anything uses it (a copy) or writes the depth it's built from
		if ( deferredChain.Chain.IsValid && (texture == deferredChain.Chain || texture == deferredChain.Depth && layout is ImageLayout.DepthTarget or ImageLayout.General or ImageLayout.CopyDestination) ) BuildDeferredChain();

		var from = Layout( texture );
		if ( GraphMeasure.Listing ) GraphMeasure.Used( List, texture.Index, texture.Generation, null, (int)layout, from != layout );
		if ( from == layout ) return;

		List.Barrier( new TextureBarrier
		{
			Texture = texture,
			OldLayout = from,
			NewLayout = layout,
			SourceStage = PipelineStage.AllCommands,
			SourceAccess = from == ImageLayout.Undefined ? MemoryAccess.None : MemoryAccess.MemoryWrite,
			DestinationStage = PipelineStage.AllCommands,
			DestinationAccess = MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite,
			MipCount = 0,
			LayerCount = 0,
		} );
		SetLayout( texture, layout );
	}

	/// <summary>Four bytes, red first, for a vertex colour.</summary>
	[StructLayout( LayoutKind.Sequential )]
	readonly struct Rgba( uint packed )
	{
		readonly uint packed = packed;
	}

	/// <summary>Mirrors the engine's <c>Vertex</c>, 76 bytes.</summary>
	[StructLayout( LayoutKind.Sequential )]
	readonly struct EngineVertex( Num.Vector3 position, Rgba color, Num.Vector4 uv )
	{
		readonly Num.Vector3 position = position;
		readonly Rgba color = color;
		readonly Num.Vector3 normal;
		readonly Num.Vector4 uv0 = uv;
		readonly Num.Vector4 uv1;
		readonly Num.Vector4 tangent;
	}
}
