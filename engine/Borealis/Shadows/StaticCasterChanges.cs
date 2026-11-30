namespace Borealis.Shadows;

/// <summary>
/// Where a world's static shadow casters have changed: added, removed, moved, hidden, made dynamic or changed in how they
/// cast. A light's static shadow cache is redrawn when a change since it was drawn reaches the light, and kept otherwise,
/// so a change on one side of a map leaves the other side's caches alone.
/// </summary>
internal sealed class StaticCasterChanges
{
	/// <summary>
	/// The most recent changes kept. A cache older than all of them is redrawn.
	/// </summary>
	const int Capacity = 256;
	const int BlockSize = 16;
	readonly Vector3[] blockMin = new Vector3[Capacity / BlockSize];
	readonly Vector3[] blockMax = new Vector3[Capacity / BlockSize];

	readonly Vector3[] mins = new Vector3[Capacity];
	readonly Vector3[] maxs = new Vector3[Capacity];
	readonly bool[] removesDepth = new bool[Capacity];

	/// <summary>
	/// How many changes there have been.
	/// </summary>
	public long Revision { get; private set; }

	/// <summary>
	/// Note a change within a box.
	/// </summary>
	public void Add( Vector3 center, Vector3 extents, bool removes = true )
	{
		var slot = (int)(Revision % Capacity);
		mins[slot] = center - extents;
		maxs[slot] = center + extents;
		removesDepth[slot] = removes;
		var block = slot / BlockSize;
		if ( slot % BlockSize == 0 )
		{
			blockMin[block] = mins[slot];
			blockMax[block] = maxs[slot];
		}
		else
		{
			blockMin[block] = Vector3.Min( blockMin[block], mins[slot] );
			blockMax[block] = Vector3.Max( blockMax[block], maxs[slot] );
		}
		Revision++;
	}

	// Non-indexed casters only take the face frustum, so its far corners also need to register as overlaps.
	internal static float CornerDistance( float depth, float halfAngle )
	{
		if ( halfAngle is not (> 0 and < 90) ) return float.PositiveInfinity;
		var tan = MathF.Tan( halfAngle.DegreeToRadian() );
		return depth * MathF.Sqrt( 1 + 2 * tan * tan ) * 1.0001f;
	}

	/// <summary>Faces touched by changes, and the subset whose existing depth may have to be erased.</summary>
	public (uint Dirty, uint Stale) Faces( long since, Vector3 center, float radius, Rotation? spot = null, float halfAngle = 0, bool cube = false )
	{
		uint all = cube ? 63u : 1u;
		if ( Revision - since > Capacity ) return (all, all);
		if ( since >= Revision ) return default;

		var radiusSquared = radius * radius;
		bool cone = spot.HasValue && halfAngle is > 0 and < 90;
		var (sin, cos) = cone ? MathF.SinCos( halfAngle.DegreeToRadian() ) : (1f, 1f);
		uint dirty = 0, stale = 0;

		for ( long revision = since; revision < Revision; ++revision )
		{
			var slot = (int)(revision % Capacity);
			if ( slot % BlockSize == 0 && Revision - revision >= BlockSize )
			{
				var block = slot / BlockSize;
				if ( Overlap( blockMin[block], blockMax[block] ) == 0 )
				{
					revision += BlockSize - 1;
					continue;
				}
			}
			var faces = Overlap( mins[slot], maxs[slot] );
			dirty |= faces;
			if ( removesDepth[slot] ) stale |= faces;
			if ( stale == all ) break;
		}
		return (dirty, stale);

		uint Overlap( Vector3 min, Vector3 max )
		{
			if ( center.Clamp( min, max ).DistanceSquared( center ) > radiusSquared ) return 0;
			if ( !cone && !cube ) return 1;
			var relative = (max + min) * 0.5f - center;
			var extents = (max - min) * 0.5f;
			if ( !cube ) return PyramidCanTouch( spot.GetValueOrDefault(), sin, cos, relative, extents ) ? 1u : 0u;

			uint faces = 0;
			for ( int i = 0; i < ShadowMapper.CubeRotations.Length; ++i )
				if ( PyramidCanTouch( ShadowMapper.CubeRotations[i], 1, 1, relative, extents ) ) faces |= 1u << i;
			return faces;
		}
	}

	static bool PyramidCanTouch( Rotation rotation, float sin, float cos, Vector3 center, Vector3 extents )
	{
		var forward = rotation.Forward;
		var along = forward * sin;
		var right = rotation.Right * cos;
		var up = rotation.Up * cos;
		return PlaneCanTouch( forward, center, extents ) && PlaneCanTouch( along + right, center, extents )
			&& PlaneCanTouch( along - right, center, extents ) && PlaneCanTouch( along + up, center, extents )
			&& PlaneCanTouch( along - up, center, extents );
	}

	static bool PlaneCanTouch( Vector3 normal, Vector3 center, Vector3 extents )
		=> Vector3.Dot( center, normal ) + Vector3.Dot( extents, normal.Abs() ) >= -0.001f;

	/// <summary>
	/// The boxes of the changes after revision <paramref name="since"/>, or false when some of them are no longer kept.
	/// </summary>
	public bool ChangesSince( long since, List<(Vector3 Min, Vector3 Max)> boxes )
	{
		boxes.Clear();
		if ( Revision - since > Capacity ) return false;

		for ( var revision = since; revision < Revision; revision++ )
		{
			var slot = (int)(revision % Capacity);
			boxes.Add( (mins[slot], maxs[slot]) );
		}

		return true;
	}
}
