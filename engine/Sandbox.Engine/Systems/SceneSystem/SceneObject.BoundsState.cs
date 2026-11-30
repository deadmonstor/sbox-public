namespace Sandbox;

public partial class SceneObject
{
	/// <summary>Where an object's world bounds come from.</summary>
	enum BoundsKind : byte
	{
		/// <summary>Kept here, changed only by <see cref="Bounds"/> or an object's own update.</summary>
		Fixed,

		/// <summary>A scene model whose animation supplies its bounds.</summary>
		Pose,

		/// <summary>Kept here, from the model's mesh instances and the transform (a rigid model's, <c>OBJECT_BOUNDS_RIGID</c>).</summary>
		Rigid,
	}

	BoundsKind _boundsKind;
	BBox _bounds;

	// SetBoundsInfinite's
	static readonly BBox InfiniteBounds = new( new Vector3( -float.MaxValue ), new Vector3( float.MaxValue ) );

	/// <summary>
	/// The world bounds as native keeps them, infinite ones included (<see cref="Bounds"/> collapses those to a point).
	/// </summary>
	internal BBox WorldBounds => _bounds;

	internal bool HasExplicitBounds { get; private set; }
	internal bool HasPoseBounds => _boundsKind == BoundsKind.Pose;

	bool SetExplicitBounds( in BBox bounds )
	{
		if ( !SetKeptBounds( bounds ) ) return false;
		_boundsKind = BoundsKind.Fixed;
		HasExplicitBounds = true;
		return true;
	}

	/// <summary>Keep bounds here from now on: a custom or dynamic object starting with infinite ones.</summary>
	internal void KeepFixedBounds( bool infinite )
	{
		_boundsKind = BoundsKind.Fixed;
		_bounds = infinite ? InfiniteBounds : BBox.FromPositionAndSize( Vector3.Zero );
	}

	/// <summary>
	/// Keep these bounds here from now on: an object whose type works its bounds out itself, as native's object
	/// does (a light from its range, a cubemap from its box), set as native's <c>SetBounds</c> keeps them.
	/// </summary>
	private protected void KeepBounds( in BBox bounds )
	{
		_boundsKind = BoundsKind.Fixed;
		SetKeptBounds( bounds );
	}

	/// <summary>Keep a rigid model's bounds here from now on, worked out from its mesh instances as native's transform does.</summary>
	void KeepRigidBounds()
	{
		// A scene model starts as a rigid one, as native's were, until its pose sets them
		_boundsKind = BoundsKind.Rigid;
		UpdateRigidBounds();
	}

	// Bounds relative to the origin still depend on the rotation, scale and enabled bodygroups, not translation.
	(int Revision, ulong Mask, Rotation Rotation, Vector3 Scale)? rigidBoundsKey;
	BBox rigidRelative;
	bool rigidBoundsMatchTransform;

	internal BBox? RigidCullingBounds => _boundsKind == BoundsKind.Rigid && rigidBoundsMatchTransform ? _bounds : null;

	void RigidBodygroupsChanged()
	{
		rigidBoundsKey = null;
		rigidBoundsMatchTransform = false;
		UpdateRigidBounds();
	}
	/// <summary>
	/// A scene model's bounds worked out from the pose its animation instance published: kept here from now on.
	/// </summary>
	private protected void SetPoseBounds( in BBox bounds )
	{
		_boundsKind = BoundsKind.Pose;
		HasExplicitBounds = false;
		SetKeptBounds( bounds );
	}

	/// <summary>Bounds set from outside, quantised as native's <c>CSceneSystem::SetObjectBounds</c> keeps them; invalid ones are ignored.</summary>
	bool SetKeptBounds( in BBox bounds )
	{
		if ( !Finite( bounds.Mins ) || !Finite( bounds.Maxs ) ) return false;
		_bounds = new BBox( new Vector3( MathF.Floor( bounds.Mins.x ), MathF.Floor( bounds.Mins.y ), MathF.Floor( bounds.Mins.z ) ),
			new Vector3( MathF.Ceiling( bounds.Maxs.x ), MathF.Ceiling( bounds.Maxs.y ), MathF.Ceiling( bounds.Maxs.z ) ) );
		return true;

		static bool Finite( in Vector3 v ) => float.IsFinite( v.x ) && float.IsFinite( v.y ) && float.IsFinite( v.z );
	}

	/// <summary>
	/// <c>CSceneObject::UpdateBoundingBoxToMatchTransform</c> for a rigid model: the transformed bounds of every mesh instance
	/// whose mesh group is on, or a point at the origin with none.
	/// </summary>
	void UpdateRigidBounds()
	{
		if ( _boundsKind != BoundsKind.Rigid || Model is not { } model || model.native.IsNull ) return;

		var transform = Transform;
		var mask = MeshGroupMask;
		var key = (model.Revision, mask, transform.Rotation, transform.Scale);
		if ( rigidBoundsKey != key )
		{
			BBox? total = null;
			var relative = transform with { Position = Vector3.Zero };
			foreach ( var (instanceMask, local) in ModelDraws.For( model ).Instances )
			{
				if ( (instanceMask & mask) == 0 ) continue;
				var world = TransformBounds( relative, local );
				total = total is { } sum ? new BBox( Vector3.Min( sum.Mins, world.Mins ), Vector3.Max( sum.Maxs, world.Maxs ) ) : world;
			}
			rigidRelative = total ?? new BBox( Vector3.Zero, Vector3.Zero );
			rigidBoundsKey = key;
		}

		rigidBoundsMatchTransform = SetKeptBounds( new( rigidRelative.Mins + transform.Position, rigidRelative.Maxs + transform.Position ) );
	}

	/// <summary><c>CMeshSystem::ChangeModel</c>'s bounds: every mesh instance's together, transformed.</summary>
	void ModelChangedBounds()
	{
		rigidBoundsKey = null;
		rigidBoundsMatchTransform = false;
		if ( _boundsKind != BoundsKind.Rigid || Model is not { } model || model.native.IsNull ) return;

		BBox? local = null;
		foreach ( var (_, bounds) in ModelDraws.For( model ).Instances )
			local = local is { } sum ? new BBox( Vector3.Min( sum.Mins, bounds.Mins ), Vector3.Max( sum.Maxs, bounds.Maxs ) ) : bounds;

		if ( local is { } box ) SetKeptBounds( TransformBounds( Transform, box ) );
	}

	/// <summary>Native's <c>TransformAABB</c>: the box's centre transformed, its extents through the absolute rotation and scale.</summary>
	internal static BBox TransformBounds( in Transform transform, in BBox local )
	{
		var center = (local.Mins + local.Maxs) * 0.5f;
		var extents = local.Maxs - center;
		var worldCenter = transform.PointToWorld( center );

		var rotation = transform.Rotation;
		var x = rotation.Forward * transform.Scale.x;
		var y = rotation.Left * transform.Scale.y;
		var z = rotation.Up * transform.Scale.z;
		var worldExtents = new Vector3(
			MathF.Abs( extents.x * x.x ) + MathF.Abs( extents.y * y.x ) + MathF.Abs( extents.z * z.x ),
			MathF.Abs( extents.x * x.y ) + MathF.Abs( extents.y * y.y ) + MathF.Abs( extents.z * z.y ),
			MathF.Abs( extents.x * x.z ) + MathF.Abs( extents.y * y.z ) + MathF.Abs( extents.z * z.z ) );

		return new BBox( worldCenter - worldExtents, worldCenter + worldExtents );
	}
}
