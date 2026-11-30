using Borealis.Gpu;
using Borealis.Source2.Shaders;

namespace Borealis.Backend;

/// <summary>
/// Drawing through material objects (<see cref="BackendDevice.MaterialObjects"/>): the same bindings as
/// <see cref="DrawModel"/> makes by reflection, but resolved once per material, way of drawing and pass state, into
/// persistent sets bound with dynamic offsets. See docs/reference/borealis-materials.md.
/// </summary>
internal sealed partial class BackendContext
{
	/// <summary>
	/// The pass's bindings for a material object: attribute constant buffers copied once per pass state into the cache's
	/// pass buffer, buffers and textures by attribute name.
	/// </summary>
	internal sealed class PassResolver( BackendContext context ) : PassBindings
	{
		long epoch = -1;
		readonly Dictionary<(uint Name, int Size), (Binding Binding, uint Offset)> constants = new();
		readonly Dictionary<(uint Name, ShaderResourceKind Kind, SpirvImageDimension Dimension, int RenderStateId), Binding> resources = new();

		public void Begin( long passEpoch )
		{
			if ( passEpoch == epoch ) return;
			epoch = passEpoch;
			constants.Clear();
			resources.Clear();
		}

		public override float[] Floats( string attribute ) => ScratchFloats( context.attributes.Get( Token( attribute ) ) );

		public override float[] LayerFloats( string attribute ) => context.LayerValue( Token( attribute ), out _ ) is { } value ? ScratchFloats( value ) : null;

		/// <summary>
		/// What the object's attributes bind for a pass resource: constant buffers copied once a frame per object (at a
		/// dynamic offset when the slot is dynamic), buffers and textures by name.
		/// </summary>
		public override bool ResolveLayer( in ShaderResource resource, ShaderStage stage, in MaterialLayout.PassInput input, bool dynamic, out Binding binding, out uint dynamicOffset )
		{
			binding = default;
			dynamicOffset = 0;
			if ( resource.Name is not { } name ) return false;

			var token = input.Token;
			var value = context.LayerValue( token, out var from );
			if ( value is null ) return false;

			var device = context.device;
			context.SceneBindingChecks?.CheckScene( stage, resource, value );
			switch ( resource.Kind )
			{
				case ShaderResourceKind.ConstantBuffer when value is byte[] data:
					{
						HandFilledConstants.CheckSize( stage, name, data.Length );
						var size = (Math.Max( data.Length, input.BufferSize ) + 15) & ~15;
						var cache = device.MaterialCache;
						var (bufferHandle, offset) = ObjectLayer.Of( from, cache ).Constants( cache, token.Value, size, data, dynamic, from.Version );
						if ( bufferHandle.IsValid )
						{
							binding = new Binding { Slot = resource.Binding, Type = BindingType.UniformBufferDynamic, Buffer = bufferHandle, Size = size };
							dynamicOffset = (uint)offset;
						}
						else
						{
							binding = cache.MaterialConstants( resource.Binding, offset, size );
							if ( dynamic ) binding.Type = BindingType.UniformBufferDynamic;
						}

						return true;
					}

				case ShaderResourceKind.Buffer when value is GpuBuffer { Resource: BackendBuffer { Live: true } buffer }:
					binding = Binding.Storage( resource.Binding, buffer.Handle );
					return true;

				case ShaderResourceKind.Texture when value is BackendTexture texture:
					binding = TextureBinding( device.Gpu, device.Defaults, texture, context.SampledLayoutOf( texture ), resource );
					return true;

				default:
					return false;
			}
		}

		public override Binding Resolve( MaterialLayout layout, int set, int slot, in ShaderResource resource, ShaderStage stage, bool dynamic, out uint dynamicOffset )
		{
			dynamicOffset = 0;
			var device = context.device;
			ref readonly var input = ref layout.Input( set, slot );
			switch ( resource.Kind )
			{
				case ShaderResourceKind.ConstantBuffer:
					{
						var value = context.attributes.Get( input.Token );
						context.SceneBindingChecks?.CheckScene( stage, resource, value );
						var data = value as byte[];
						if ( data is not null ) HandFilledConstants.CheckSize( stage, resource.Name, data.Length );
						var size = Math.Max( data?.Length ?? 0, input.BufferSize );

						if ( size == 0 )
						{
							var placeholder = layout.Placeholder( set, slot );
							if ( dynamic ) placeholder.Type = BindingType.UniformBufferDynamic;
							return placeholder;
						}

						size = (size + 15) & ~15;
						if ( !dynamic )
						{
							// Past the device's dynamic limit: kept by content, so the set pointing at it stays valid
							Span<byte> padded = stackalloc byte[size];
							padded.Clear();
							data?.CopyTo( padded );
							return device.MaterialCache.MaterialConstants( resource.Binding, device.MaterialCache.KeepPassConstants( padded, size ), size );
						}

						var key = (input.Token.Value, size);
						if ( !constants.TryGetValue( key, out var found ) )
						{
							var cache = device.MaterialCache;
							var offset = cache.TryAllocatePassConstants( size, out var target );
							if ( offset >= 0 )
							{
								target.Clear();
								data?.CopyTo( target );
								found = (new Binding { Slot = resource.Binding, Type = BindingType.UniformBufferDynamic, Buffer = cache.PassBuffer, Size = size }, (uint)offset);
							}
							else
							{
								var kept = cache.KeepPassConstants( data.AsSpan(), size );
								found = (cache.MaterialConstants( resource.Binding, kept, size ) with { Type = BindingType.UniformBufferDynamic }, 0);
							}
							constants[key] = found;
						}

						dynamicOffset = found.Offset;
						return found.Binding with { Slot = resource.Binding };
					}

				default:
					{
						var key = (input.Token.Value, resource.Kind, resource.Dimension, resource.Variable?.RenderStateId ?? 0);
						if ( !resources.TryGetValue( key, out var found ) )
						{
							var value = context.attributes.Get( input.Token );
							context.SceneBindingChecks?.CheckScene( stage, resource, value is TextureMip mip ? mip.Texture : value );
							// A hidden counter binds its placeholder here, as before counters were told apart
							found = resource.Kind == ShaderResourceKind.Buffer
								? value is GpuBuffer { Resource: BackendBuffer { Live: true } buffer } ? Binding.Storage( resource.Binding, buffer.Handle ) : layout.Placeholder( set, slot )
								: resource.Kind == ShaderResourceKind.Counter ? layout.Placeholder( set, slot ) : context.AttributeTexture( resource, value );
							resources[key] = found;
						}

						return found with { Slot = resource.Binding };
					}
			}
		}
	}

	PassResolver passResolver;
	BindingChecks sceneBindingChecks;
	BindingChecks SceneBindingChecks => ShaderDrawer.CheckBindingsByDefault ? sceneBindingChecks ??= new BindingChecks( Gpu ) : null;
	long passEpoch;

	// What the previous draw drew with, so the timings can tell a bind from a draw of the same material again
	GpuMaterial timedMaterial;
	uint timedMode;
	long timedLayer;

	public override bool DrawModel( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, int firstInstance, int instances, int depthBias = 0, float slopeScaledDepthBias = 0, bool stripPixelShader = false, bool skinned = false, int textureSize = TextureSizes.All )
	{
		device.AskTextures( material, textureSize );
		return Draw( material, shaderMode, mesh, draw, firstInstance, instances, depthBias, slopeScaledDepthBias, stripPixelShader, skinned, default );
	}

	/// <summary>A model draw, direct or indirect, through material objects or by reflection; timed when the device times draws, counted while a census runs.</summary>
	bool Draw( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, int firstInstance, int instances, int depthBias, float slopeScaledDepthBias, bool stripPixelShader, bool skinned, in IndirectDraws indirect )
	{
		if ( Census ) return DrawCounted( material, shaderMode, mesh, draw, firstInstance, instances, depthBias, slopeScaledDepthBias, stripPixelShader, skinned, indirect );
		if ( drawScopes >= 0 ) return DrawScoped( material, shaderMode, mesh, draw, firstInstance, instances, depthBias, slopeScaledDepthBias, stripPixelShader, skinned, indirect );
		return DrawTimed( material, shaderMode, mesh, draw, firstInstance, instances, depthBias, slopeScaledDepthBias, stripPixelShader, skinned, indirect );
	}

	bool DrawTimed( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, int firstInstance, int instances, int depthBias, float slopeScaledDepthBias, bool stripPixelShader, bool skinned, in IndirectDraws indirect )
	{
		if ( !device.TimeDraws ) return DrawUntimed( material, shaderMode, mesh, draw, firstInstance, instances, depthBias, slopeScaledDepthBias, stripPixelShader, skinned, indirect );

		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		var drawn = DrawUntimed( material, shaderMode, mesh, draw, firstInstance, instances, depthBias, slopeScaledDepthBias, stripPixelShader, skinned, indirect );
		var ticks = System.Diagnostics.Stopwatch.GetTimestamp() - start;

		// A bind: a different material or mode from the draw before, as Source 2's context would rebind. Of the rest, an
		// object change: the same material with other object attributes (Source 2 rebinds then too)
		var bind = !ReferenceEquals( material, timedMaterial ) || shaderMode.Value != timedMode;
		var objectChange = !bind && layerEpoch != timedLayer;
		(timedMaterial, timedMode, timedLayer) = (material, shaderMode.Value, layerEpoch);
		device.DrawTimes.Add( ticks, bind, drawn, objectChange );
		if ( !drawn ) device.DrawTimes.Fail( material?.Name, shaderMode.Value );
		else if ( indirect.Count > 0 ) device.DrawTimes.AddIndirect( indirect.Count );
		return drawn;
	}

	/// <summary>
	/// A model draw through material objects or by reflection; new-tier (Slang) materials on their own small path
	/// (BackendContext.Surfaces.cs).
	/// </summary>
	bool DrawUntimed( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, int firstInstance, int instances, int depthBias, float slopeScaledDepthBias, bool stripPixelShader, bool skinned, in IndirectDraws indirect )
	{
		if ( material is SurfaceMaterial surface )
		{
			// Where the surface can't draw (a mode it has no pass for), the .shader it stands in for does
			if ( DrawSurface( surface, shaderMode, mesh, draw, firstInstance, instances, depthBias, slopeScaledDepthBias, stripPixelShader, indirect ) ) return true;
			if ( surface.Fallback is not { } fallback ) return false;
			material = fallback;
		}

		BackendMaterial.TakeCompiling();
		var drawn = device.MaterialObjects
			? DrawWithMaterialObject( material, shaderMode, mesh, draw, firstInstance, instances, depthBias, slopeScaledDepthBias, stripPixelShader, skinned, indirect )
			: DrawByReflection( material, shaderMode, mesh, draw, firstInstance, instances, depthBias, slopeScaledDepthBias, stripPixelShader, skinned, indirect );

		// A package material whose module is still compiling draws the standard surface in its place meanwhile
#pragma warning disable CA2000 // The device keeps it with the material
		if ( drawn || !BackendMaterial.TakeCompiling() || material is not BackendMaterial backend || device.CompilingStandInFor( backend ) is not { } standIn ) return drawn;
#pragma warning restore CA2000
		device.CountCompilingStandIn();
		return DrawSurface( standIn, shaderMode, mesh, draw, firstInstance, instances, depthBias, slopeScaledDepthBias, stripPixelShader, indirect );
	}

	// The last draw's lookups, which the next draw of the same material the same way reuses
	BackendMaterial lastMaterial;
	uint lastMode;
	int lastLayout;
	long lastEpoch = -1;
	long lastSpecializationLayer;
	string lastLayerCombos = "";
	ShaderVariant lastVariant;
	bool lastTwoSided;
	MaterialObjectCache.Key lastKey;
	MaterialObject lastObject;
	readonly Dictionary<(ShaderFile Shader, uint Mode), string> modeNames = new();
	Func<string, int?> comboLookup, specializationLookup;
	readonly Dictionary<BackendMaterial.ShaderInputs, (long Epoch, string Layer, long SpecializationLayer, string Key)> comboKeys = new( ReferenceEqualityComparer.Instance );

	/// <summary>An attribute's texture for a pass binding, readable where this context records, else the default.</summary>
	Binding AttributeTexture( in ShaderResource resource, object value )
	{
		if ( value is TextureMip { Texture: BackendTexture { IsValid: true } single, Mip: var mip }
			&& single.Dimension == TextureDimension.Texture2D && single.Samples == 1 && resource.Dimension == SpirvImageDimension.Texture2D
			&& SampledLayoutOf( single ) == ImageLayout.ShaderRead )
		{
			var srgb = resource.Variable.RenderStateId == 1 && BackendDevice.FormatOf( single ).HasSrgb();
			return Binding.Sampled( resource.Binding, MipView( single, mip, srgb ) );
		}
		var texture = value as BackendTexture;
		return TextureBinding( device.Gpu, device.Defaults, texture, texture is null ? ImageLayout.Undefined : SampledLayoutOf( texture ), resource );
	}

	/// <summary>
	/// A texture binding with the checks <see cref="Texture"/> makes: ready to sample (<paramref name="layout"/> is where
	/// the recording has it) and the shape the shader expects, else the default.
	/// </summary>
	internal static Binding TextureBinding( Device gpu, ShaderDefaults defaults, BackendTexture texture, ImageLayout layout, in ShaderResource resource )
	{
		var expected = resource.Dimension switch
		{
			SpirvImageDimension.Cube => TextureDimension.TextureCube,
			SpirvImageDimension.CubeArray => TextureDimension.TextureCubeArray,
			SpirvImageDimension.Texture3D => TextureDimension.Texture3D,
			SpirvImageDimension.Texture2DArray => TextureDimension.Texture2DArray,
			_ => TextureDimension.Texture2D,
		};

		var multisampled = resource.Dimension == SpirvImageDimension.Texture2DMS;
		if ( texture is { IsValid: true } && (texture.Dimension != expected || (texture.Samples > 1) != multisampled) )
		{
			BindingChecks.WrongShape( resource.Name, expected, multisampled, texture );
			return defaults.For( resource );
		}

		if ( texture is not { IsValid: true } || layout != ImageLayout.ShaderRead ) return defaults.For( resource );

		var srgb = resource.Variable.RenderStateId == 1 && gpu.InfoOf( texture.Handle ).Format.HasSrgb();
		return Binding.Sampled( resource.Binding, texture.Handle, srgb );
	}

	bool DrawWithMaterialObject( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, int firstInstance, int instances, int depthBias, float slopeScaledDepthBias, bool stripPixelShader, bool skinned, in IndirectDraws indirect = default )
	{
		if ( material is not BackendMaterial m || mesh.Geometry is not IBackendGeometry source || !source.Use() ) return false;
		m.RefreshShaderRevision( device.Shaders );
		if ( m.Shader is not { } shader ) return false;
		if ( (indirect.InstanceIds ?? InstanceIds?.Resource as BackendBuffer) is not { } instanceIds ) return false;
		if ( !EnsureScope() ) return false;

		var r = recording;
		var cache = device.MaterialCache;
		var resolver = Resolver( cache );

		// A new pass state whenever the attributes changed or a scope opened (a texture may have changed layout)
		NextPassState( cache );

		resolver.Begin( passEpoch );

		var specializationLayer = SpecializationLayer( m.Inputs );
		ShaderVariant variant;
		var layoutVersion = m.LayoutVersion;
		if ( ReferenceEquals( m, lastMaterial ) && layoutVersion == lastLayout && shaderMode.Value == lastMode && passEpoch == lastEpoch && ReferenceEquals( layerCombos, lastLayerCombos ) && specializationLayer == lastSpecializationLayer && TwoSided == lastTwoSided )
		{
			variant = lastVariant;
		}
		else
		{
			var mode = CachedModeName( shader, shaderMode );
			if ( mode is null ) return false;
			comboLookup ??= name => LookupCombo( Token( name ) );
			specializationLookup ??= name => Integer( Lookup( Token( name ) ) );
			variant = KeyedVariant( m, mode, gpuDriven: false, out var pending );
			specializationLayer = SpecializationLayer( m.Inputs );
			if ( TwoSided ) variant = variant?.TwoSided;
			if ( !pending && variant is not null )
				(lastMaterial, lastMode, lastLayout, lastEpoch, lastLayerCombos, lastSpecializationLayer, lastVariant, lastTwoSided) = (m, shaderMode.Value, layoutVersion, passEpoch, layerCombos, specializationLayer, variant, TwoSided);
		}

		if ( variant?.Vertex?.Bytecode is null ) return false;

		var color = r.Color is null ? Format.Unknown : FormatOfTarget( r.Color, r.Srgb );
		var depth = r.Depth is null ? Format.Unknown : BackendDevice.FormatOf( r.Depth );
		var stencil = depth.HasStencil() ? OverlayStencil : OverlayStencil.None;
		var noColor = stripPixelShader || r.Color is null;
		var depthOnly = StripsPixelShader( m, variant, noColor, stripPixelShader, LookupCombo( OpaqueFadeCombo ) is > 0 );
		var geometry = DepthGeometry( GeometryFor( source, draw ), variant, depthOnly );
		var key = new MaterialObjectCache.Key( m, variant, geometry.Layout, noColor ? Format.Unknown : color, depth, (r.Color ?? r.Depth).Samples, depthOnly, geometry.UncompressedTangentFrame, Normals: !noColor && r.Normals is not null, Tools: noColor ? ToolsPass.None : ToolsViewStage.ReadyPass( device.Shaders, ToolsPass ), Stencil: stencil, Waits: waitsForPipelines );

		var materialObject = lastObject is not null && key.Same( lastKey ) && !lastObject.Stale ? lastObject : cache.Get( key, immediate: false, (device, geometry.Layout, key), static ( s, layout ) => s.device.Pipeline( s.key.Variant, s.Layout, s.key.Color, s.key.Depth, s.key.Samples, s.key.DepthOnly, layout.Sets, normals: s.key.Normals, tools: s.key.Tools, stencil: s.key.Stencil, waits: s.key.Waits ) );
		(lastKey, lastObject) = (key, materialObject);

		resolver.LayerEpoch = layerEpoch;
		materialObject.Bind( r.List, ref r.Pipeline, passEpoch, resolver );
		r.Binder = null;

		if ( noColor ) r.List.SetDepthBias( depthBias, slopeScaledDepthBias );
		else if ( variant.State.HasDepthBias ) r.List.SetDepthBias( variant.State.DepthBiasConstant, variant.State.DepthBiasSlope, variant.State.DepthBiasClamp );
		BackendDevice.SetStencilReference( r.List, depth, stencil, variant.State );

		RecordDraw( r.List, geometry, instanceIds, draw, firstInstance, instances, indirect, variant );
		return true;
	}

	/// <summary>This context's pass resolver, with its slot in the cache's objects.</summary>
	PassResolver Resolver( MaterialObjectCache cache )
	{
		if ( passResolver is not null ) return passResolver;
		return passResolver = new PassResolver( this ) { Slot = cache.NewSlot() };
	}

	/// <summary>A new pass state when the attributes changed since the last one, or a scope opened.</summary>
	void NextPassState( MaterialObjectCache cache )
	{
		BindViewSet( recording.List );
		var version = attributes.Version;
		if ( recording.BindVersion == version ) return;
		recording.BindVersion = version;
		passEpoch = cache.NextEpoch();
	}

	/// <summary>
	/// Run a compute shader through its material object: the variant's sets, persistent, with constants written once
	/// per value, as <see cref="DrawWithMaterialObject"/> binds draws.
	/// </summary>
	void DispatchWithMaterialObject( BackendMaterial material, ShaderVariant variant, int x, int y, int z )
	{
		var r = recording;
		var cache = device.MaterialCache;
		var resolver = Resolver( cache );
		NextPassState( cache );
		resolver.Begin( passEpoch );

		var key = new MaterialObjectCache.Key( material, variant, null, Format.Unknown, Format.Unknown, 0, false, false );
		var materialObject = cache.Get( key, immediate: false, (device, variant), static ( s, layout ) => s.device.ComputePipeline( s.variant, layout.Sets ) );
		var bound = default( PipelineHandle );
		resolver.LayerEpoch = 0;
		materialObject.Bind( r.List, ref bound, passEpoch, resolver );
		r.Pipeline = default;
		r.Binder = null;

		var (gx, gy, gz) = variant.Compute.Bytecode.ThreadGroupSize;
		r.List.Dispatch( (x + Math.Max( gx, 1 ) - 1) / Math.Max( gx, 1 ), (y + Math.Max( gy, 1 ) - 1) / Math.Max( gy, 1 ), (z + Math.Max( gz, 1 ) - 1) / Math.Max( gz, 1 ) );
	}

	string CachedModeName( ShaderFile shader, StringToken mode )
	{
		if ( modeNames.TryGetValue( (shader, mode.Value), out var name ) ) return name;
		return modeNames[(shader, mode.Value)] = ModeName( shader, mode );
	}

	long SpecializationLayer( BackendMaterial.ShaderInputs inputs ) => inputs.Specialization.Length == 0 ? 0 : layerEpoch;

	/// <summary>
	/// The material's variant (or GPU-driven variant) for a mode, keyed from its inputs as they are now: made again with the
	/// key made again when another worker widened them (<see cref="BackendMaterial.Variant(ShaderLibrary, string, string, BackendMaterial.ShaderInputs, Func{string, int?}, Func{string, int?}, out bool, out bool)"/>)
	/// between the key and the variant, so a key that doesn't tell an attribute's values apart never finds or keeps one made
	/// with a value of it. <paramref name="byValue"/> makes the key from the values alone (<see cref="ComboKeyByValue"/>), for
	/// draws that don't move the pass state on when they change.
	/// </summary>
	internal ShaderVariant KeyedVariant( BackendMaterial material, string mode, bool gpuDriven, out bool pending, bool byValue = false )
	{
		comboLookup ??= name => LookupCombo( Token( name ) );
		specializationLookup ??= name => Integer( Lookup( Token( name ) ) );
		while ( true )
		{
			var inputs = material.Inputs;
			var key = byValue ? ComboKeyByValue( inputs, mode ) : ComboKey( inputs, mode, SpecializationLayer( inputs ) );
			var variant = gpuDriven
				? material.GpuDrivenVariant( device.Shaders, mode, key, inputs, comboLookup, specializationLookup, out pending, out var stale )
				: material.Variant( device.Shaders, mode, key, inputs, comboLookup, specializationLookup, out pending, out stale );
			if ( !stale ) return variant is not null && variant.Compute is null && !SceneBindingsSupported( variant ) ? null : variant;
		}
	}

	sealed record SceneBindings( bool Supported );
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShaderVariant, SceneBindings> sceneBindings = new();

	static bool SceneBindingsSupported( ShaderVariant variant ) => sceneBindings.GetValue( variant, static v =>
	{
		foreach ( ref readonly var resource in v.ResourceSpan )
		{
			if ( resource.Kind != ShaderResourceKind.StorageTexture ) continue;
			BindingChecks.SayOnce( $"{v.Vertex?.ToString() ?? v.Pixel?.ToString()}: storage texture '{resource.Name}' is not supported for scene draws; write it from a standalone pass instead" );
			return new( false );
		}
		return new( true );
	} ).Supported;

	/// <summary>The variant key for a shader's inputs as the draw now would ask, with the object attributes set now.</summary>
	internal string ComboKey( BackendMaterial.ShaderInputs inputs, string mode ) => ComboKey( inputs, mode, SpecializationLayer( inputs ) );

	string ComboKey( BackendMaterial.ShaderInputs inputs, string mode, long specializationLayer )
	{
		if ( comboKeys.TryGetValue( inputs, out var cached ) && cached.Epoch == passEpoch && ReferenceEquals( cached.Layer, layerCombos ) && cached.SpecializationLayer == specializationLayer && cached.Key.StartsWith( mode, StringComparison.Ordinal ) && (cached.Key.Length == mode.Length || cached.Key[mode.Length] == ';') ) return cached.Key;

		var made = ComboKeyByValue( inputs, mode );
		comboKeys[inputs] = (passEpoch, layerCombos, specializationLayer, made);
		return made;
	}

	/// <summary>
	/// <see cref="ComboKey(BackendMaterial.ShaderInputs, string, long)"/> from the values as they are now: values seen before (another pass, an earlier frame) give the
	/// key made then, so it isn't built again.
	/// </summary>
	string ComboKeyByValue( BackendMaterial.ShaderInputs inputs, string mode )
	{
		if ( !ComboBits( inputs, out var combos, out var specialization ) ) return BuildComboKey( inputs, mode );

		var known = (inputs, mode, combos, specialization);
		if ( !comboKeysByValue.TryGetValue( known, out var key ) )
		{
			if ( comboKeysByValue.Count >= 4096 ) comboKeysByValue.Clear();
			comboKeysByValue[known] = key = BuildComboKey( inputs, mode );
		}

		return key;
	}

	readonly Dictionary<(BackendMaterial.ShaderInputs Inputs, string Mode, ulong Combos, ulong Specialization), string> comboKeysByValue = new();

	/// <summary>
	/// The values <see cref="BuildComboKey"/> reads, a byte each: the shader's dynamic combos, then its specialization
	/// attributes. False when there are more than eight of either or a value doesn't fit.
	/// </summary>
	bool ComboBits( BackendMaterial.ShaderInputs inputs, out ulong combos, out ulong specialization )
	{
		combos = specialization = 0;
		var shift = 0;
		foreach ( var (_, token) in inputs.Combos )
		{
			var value = LookupCombo( token ) ?? 0;
			if ( shift == 64 || (uint)value > byte.MaxValue ) return false;
			combos |= (ulong)value << shift;
			shift += 8;
		}

		shift = 0;
		foreach ( var (_, token) in inputs.Specialization )
		{
			var value = Integer( Lookup( token ) );
			var packed = value.HasValue ? (ulong)(uint)value.Value + 1 : 0;
			if ( shift == 64 || packed > byte.MaxValue ) return false;
			specialization |= packed << shift;
			shift += 8;
		}

		return true;
	}

	string BuildComboKey( BackendMaterial.ShaderInputs inputs, string mode )
	{
		var key = new System.Text.StringBuilder( mode );
		foreach ( var (name, token) in inputs.Combos )
		{
			if ( LookupCombo( token ) is int value && value != 0 ) key.Append( ';' ).Append( name ).Append( '=' ).Append( value );
		}
		foreach ( var (name, token) in inputs.Specialization )
		{
			if ( Integer( Lookup( token ) ) is int value ) key.Append( ";#" ).Append( name ).Append( '=' ).Append( value );
		}
		return key.ToString();
	}
}
