namespace Borealis.Culling;

/// <summary>
/// Conservative projected-size culling. A sun cascade can cull by its own texel size instead (<see cref="ForPass"/>).
/// </summary>
internal readonly struct SizeCull
{
	readonly Vector3 _sizePlane, _absSizePlane;
	readonly float _sizeOffset;

	// Orthographic or texel-sized: the squared bounding-sphere radius below which an object is culled, wherever it is
	readonly float _minRadiusSquared;

	public SizeCull( RenderView view ) : this( view, view.SizeCullThreshold ) { }

	SizeCull( RenderView view, float threshold )
	{
		// Projected size doesn't depend on depth in an orthographic view: a fixed radius, a fraction of half its width as the
		// projection that draws it has it (a custom one's, not OrthoSize's). A width or threshold that isn't positive and
		// finite, or a projection that isn't orthographic, culls nothing
		if ( view.Orthographic )
		{
			var width = OrthographicWidth( view.UnjitteredViewToProjection );
			var minRadius = width * threshold * 0.5f;
			if ( width > 0 && threshold > 0 && float.IsFinite( minRadius ) ) _minRadiusSquared = minRadius * minRadius;
			return;
		}

		if ( !(threshold > 0) || !float.IsFinite( threshold ) ) return;

		var matrix = view.UnjitteredWorldToProjection;
		var x = new Vector3( matrix.M11, matrix.M21, matrix.M31 );
		var y = new Vector3( matrix.M12, matrix.M22, matrix.M32 );
		var w = new Vector3( matrix.M14, matrix.M24, matrix.M34 );
		if ( w.LengthSquared == 0.0f ) return;
		// The NDC gradients are (x - ndc.x * w) / clipW and the corresponding expression for y.
		// A convex norm reaches its maximum at an endpoint, so use ±1 for the visible part of the frustum.
		var gradient = MathF.Sqrt( MathF.Max( MathF.Max( (x - w).LengthSquared, (x + w).LengthSquared ),
			MathF.Max( (y - w).LengthSquared, (y + w).LengthSquared ) ) );
		if ( gradient <= 0 || !float.IsFinite( gradient ) ) return;

		var scale = threshold / gradient;
		_sizePlane = w * scale;
		_absSizePlane = _sizePlane.Abs();
		_sizeOffset = matrix.M44 * scale;
	}

	/// <summary>
	/// The width in view-space units an orthographic view-to-projection matrix (row vectors) takes across clip space's two
	/// units, or 0 when it isn't orthographic (its w depends on position) or has no width.
	/// </summary>
	internal static float OrthographicWidth( in Matrix projection )
	{
		if ( projection.M14 != 0 || projection.M24 != 0 || projection.M34 != 0 || projection.M44 == 0 ) return 0;
		var scale = MathF.Sqrt( projection.M11 * projection.M11 + projection.M21 * projection.M21 ) / MathF.Abs( projection.M44 );
		return scale > 0 && float.IsFinite( scale ) ? 2 / scale : 0;
	}

	SizeCull( float minRadius )
	{
		_minRadiusSquared = minRadius * minRadius;
	}

	/// <summary>
	/// How many of a local light's shadow texels wide a caster's bounding sphere must be, seen from the light, to draw into
	/// its map.
	/// </summary>
	public static float LocalTexels { get; set; } = 1.0f;

	/// <summary>
	/// How many of a cascade's texels wide a caster's bounding sphere must be to draw into it.
	/// </summary>
	public static float CascadeTexels { get; set; } = 1.0f;

	/// <summary>
	/// The size cull a view's objects take: a sun cascade's by its own texel size (<see cref="ViewPass.TexelSized"/>), a
	/// local light's by its map's texels from the light (<see cref="LocalTexels"/>), every other view's by its root view's
	/// screen. A local light's map is shared by every camera with the same tags in a frame and kept across frames, so what it
	/// holds mustn't depend on which camera drew it: a distant camera drawing it first would leave out casters a nearer one
	/// sees.
	/// </summary>
	public static SizeCull ForPass( ViewPass pass )
	{
		if ( pass.IsShadow && pass.LightSphere is not null )
		{
			var light = pass.View;
			var texels = LocalTexels / MathF.Max( light.Viewport.Width, 1 );
			return new SizeCull( light, texels );
		}

		if ( !pass.TexelSized ) return new SizeCull( pass.Root );

		var view = pass.View;
		var texel = view.OrthoSize.x / MathF.Max( view.Viewport.Width, 1 );
		return new SizeCull( texel * CascadeTexels * 0.5f );
	}

	public bool Enabled => _sizePlane.LengthSquared > 0 || _minRadiusSquared > 0;

	/// <summary>
	/// The scaled clip-W plane, or a negated square radius with a zero normal for orthographic culling.
	/// Zero disables culling. GPU culls apply the same test.
	/// </summary>
	public Vector4 CameraAndThreshold => _minRadiusSquared > 0 ? new( 0, 0, 0, -_minRadiusSquared )
		: new( _sizePlane, _sizeOffset );

	/// <summary>
	/// Whether an object with these world bounds is too small to draw.
	/// </summary>
	public bool Culls( in Vector3 center, in Vector3 extents )
	{
		if ( _minRadiusSquared > 0 ) return extents.LengthSquared < _minRadiusSquared;
		var limit = Vector3.Dot( _sizePlane, center ) + _sizeOffset - Vector3.Dot( _absSizePlane, extents );
		return limit > 0 && extents.LengthSquared < limit * limit;
	}

	/// <summary>
	/// Conservatively reject a whole box using its maximum radius and nearest supported clip W.
	/// </summary>
	public bool CullsAll( in Vector3 min, in Vector3 max )
	{
		return Culls( (max + min) * 0.5f, (max - min) * 0.5f );
	}
}
