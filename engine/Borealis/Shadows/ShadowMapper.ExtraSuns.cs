namespace Borealis.Shadows;

internal partial class ShadowMapper
{
	/// <summary>
	/// How far from the camera an extra sun's shadow map reaches, in world units. Beyond it the sun is unshadowed.
	/// </summary>
	internal static float ExtraSunShadowDistance { get; set; } = 3000;

	static readonly string[] ExtraSunNames = ["Extra Sun 0", "Extra Sun 1", "Extra Sun 2", "Extra Sun 3", "Extra Sun 4", "Extra Sun 5", "Extra Sun 6", "Extra Sun 7"];

	/// <summary>
	/// Draw extra sun <paramref name="sun"/>'s shadow (<see cref="SceneLighting.ExtraSuns"/>): one orthographic map, fit to
	/// the view out to <see cref="ExtraSunShadowDistance"/> as a single cascade is and snapped to its texels, drawn every
	/// frame. A second sun's four cascades cost about what the sun's do, so this is the cheaper shadow. It's a projected
	/// shadow, which shaders read with <c>ProjectedShadow::GetSunVisibility</c>; returns its index, or none.
	/// </summary>
	internal uint FindOrCreateExtraSunShadow( int sun, in ShadowLight light )
	{
		(Denied, Granted) = (ShadowDenial.None, 0);
		if ( View.IsSkybox || View.NoShadows )
			return InvalidShadowIndex;

		if ( sun >= ExtraSunNames.Length || GPUProjectedShadows.Count >= ProjectedShadowBufferSize )
		{
			Denied = ShadowDenial.Full;
			return InvalidShadowIndex;
		}

		int size = Renderer.BudgetSunResolution( sun, 1, MaxCascadeResolution, extraSun: true );
		if ( size == 0 )
		{
			Denied = ShadowDenial.Budget;
			return InvalidShadowIndex;
		}
		var rotation = light.Direction.EulerAngles.ToRotation();
		Span<Cascade> fit = stackalloc Cascade[1];
		if ( GetCascades( fit, View, rotation, 1, 1.0f, ExtraSunShadowDistance, 0.0f, size ) == 0 )
			return InvalidShadowIndex;

		var cascade = fit[0];
		var target = Renderer.GetExtraSunTarget( sun, size );

		var shadowView = new ShadowViewDesc
		{
			Name = ExtraSunNames[sun],
			Position = cascade.Origin,
			Rotation = rotation,
			Orthographic = true,
			ZNear = cascade.Near,
			ZFar = cascade.Far,
			Width = cascade.Width,
			Height = cascade.Height,
			Resolution = size,
			Target = target,

			// Baked suns leave static casters to the lightmaps
			StaticFilter = light.Baked ? StaticFilter.NoStatic : StaticFilter.Any,
			DepthBias = ShadowDepthBias,
			SlopeScaledDepthBias = ShadowSlopeScale,
			TexelSized = TexelSizedCascades,
			TexelLods = TexelSizedCascades,
		};

		// Drawn for this view's pixels alone, it leaves out casters whose shadows miss them. Pixels anywhere in its square
		// read it, whatever their depth: the cylinder along the light around the square
		if ( CullsByReceivers && !View.IsReflection && !View.ReadsShadowsOffSurfaces )
		{
			var radius = cascade.Width * 0.5f * MathF.Sqrt( 2.0f );
			shadowView.Receivers = ShadowReceivers.For( View, rotation.Forward, cascade.SphereCenter, radius, cascade.SphereCenter, radius, ReceiverMarginTexels * cascade.Width / size, cylinders: true );
			shadowView.HasReceivers = true;
		}

		Matrix viewProjection = Renderer.RenderShadowView( shadowView );

		Matrix scaleBias = Matrix.Identity;
		scaleBias._numerics[0, 0] = 0.5f;
		scaleBias._numerics[1, 1] = -0.5f;
		scaleBias._numerics[0, 3] = 0.5f;
		scaleBias._numerics[1, 3] = 0.5f;

		GPUProjectedShadow shadow;
		// The bias in the compared depth, and in w as well, which an extra sun's orthographic lookup doesn't read otherwise (it's
		// 1): the lookup takes it back out to test whether a receiver is in the map's depth range, so the bias only moves the
		// comparison (projected_shadow.slangh, GetSunVisibility)
		shadow.WorldToShadowMatrix = WithCompareBias( scaleBias * viewProjection.Transpose(), light.Bias );
		shadow.WorldToShadowMatrix._numerics.M44 += light.Bias;
		shadow.ShadowMapTextureIndex = 0; // filled in by ResolveTextureIndices
		shadow.ShadowHardness = 1.0f + light.Hardness * 4.0f;
		shadow.InvShadowMapRes = 1.0f / size;

		GPUProjectedShadows.Add( shadow );
		ProjectedShadowMaps.Add( target );
		ShadowsAllocated++;
		Granted = size;
		return (uint)(GPUProjectedShadows.Count - 1);
	}
}
