using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis;

/// <summary>
/// Render objects and dense bounds/transform arrays, equivalent to native's <c>CSceneWorld</c>.
/// Objects update arrays on change so culling avoids chasing references.
/// </summary>
public sealed class RenderWorld
{
	const int InitialCapacity = 64;

	/// <summary>
	/// How many sub-worlds a world can hold (<see cref="RenderObject.SubWorld"/>): one bit each of <see cref="RenderView.SubWorlds"/>.
	/// </summary>
	public const int MaxSubWorlds = 64;

	RenderObject[] _objects = new RenderObject[InitialCapacity];
	int[] _objectTypeIndices = new int[InitialCapacity];
	Vector3[] _boundsCenters = new Vector3[InitialCapacity];
	Vector3[] _boundsExtents = new Vector3[InitialCapacity];
	Matrix[] _localToWorld = new Matrix[InitialCapacity];
	int[] _treeLeaves = new int[InitialCapacity];
	int[] _drawVersions = new int[InitialCapacity];
	int[] _entryVersions = new int[InitialCapacity];
	long[] _changedAt = new long[InitialCapacity];
	byte[] _subWorlds = new byte[InitialCapacity];

	/// <summary>
	/// Spatial index of size-culled objects.
	/// </summary>
	internal SpatialTree Tree { get; } = new();

	/// <summary>
	/// Dynamic-only spatial index for baked-light shadows and cached lights' dynamic passes. Static objects that animate
	/// vertices (<see cref="RenderObject.AnimatesVertices"/>) are in it too: lights draw them live.
	/// </summary>
	internal SpatialTree DynamicTree { get; } = new( tracksCasters: true );

	/// <summary>
	/// Objects whose materials don't yet say whether they animate vertices (<see cref="RenderObject.AnimationPending"/>, a
	/// surface still compiling): <see cref="ResolveAnimation"/> asks again each frame until they do.
	/// </summary>
	internal HashSet<RenderObject> PendingAnimation { get; } = new( ReferenceEqualityComparer.Instance );

	// What ResolveAnimation asks, as it was before it asked: asking takes an object out of the set
	readonly List<RenderObject> resolving = new();

	/// <summary>Reuse pending mesh classifications across the worlds collected by one owner pass.</summary>
	internal static AnimationResolve BeginAnimationResolve() => new( RenderMesh.ResolvingAnimation );

	internal readonly ref struct AnimationResolve
	{
		readonly bool nested;

		internal AnimationResolve( bool nested )
		{
			this.nested = nested;
			RenderMesh.ResolvingAnimation = true;
		}

		public void Dispose()
		{
			if ( !nested ) RenderMesh.EndAnimationResolve();
		}
	}

	/// <summary>
	/// Ask the objects in <see cref="PendingAnimation"/> again; one whose answer is known now updates the lights' static caches
	/// through <see cref="RenderObject.UpdateAnimation"/>.
	/// </summary>
	internal void ResolveAnimation()
	{
		if ( PendingAnimation.Count == 0 ) return;
		resolving.Clear();
		resolving.AddRange( PendingAnimation );
		using var pass = BeginAnimationResolve();
		try
		{
			foreach ( var obj in resolving )
				if ( PendingAnimation.Contains( obj ) ) obj.UpdateAnimation();
		}
		finally
		{
			resolving.Clear();
		}
	}

	// Each object's leaf in DynamicTree, or NotAdded
	int[] _dynamicTreeLeaves = new int[InitialCapacity];

	// When each object last moved or changed how it casts (SettledCasters.Now), and how often it did after it had settled
	ulong[] _movedStamps = new ulong[InitialCapacity];
	byte[] _settleMoves = new byte[InitialCapacity];

	/// <summary>
	/// When each object last moved or changed how it casts, by index, as a <see cref="Shadows.SettledCasters"/> stamp; it
	/// counts as settled once that's old enough.
	/// </summary>
	internal ReadOnlySpan<ulong> MovedStamps => _movedStamps.AsSpan( 0, Count );

	/// <summary>
	/// Counts up whenever a moved stamp is written or an object's <see cref="RenderObject.AnimatesVertices"/> may have changed
	/// (adding and removing objects counts <see cref="Structure"/>): what keeps a list made from those finds out it's stale.
	/// </summary>
	internal long MovedVersion { get; private set; }

	/// <summary>
	/// Where settled casters that aren't static moved or changed, so the sun's cached far cascade, which holds them, is redrawn
	/// when a change reaches it.
	/// </summary>
	internal StaticCasterChanges SettledChanges { get; } = new();

	/// <summary>
	/// Objects outside the spatial trees, encoded for the candidate lists.
	/// </summary>
	readonly List<int> _unculledCandidates = [];
	readonly List<int> _unculledShadowCandidates = [];
	(int Main, int Shadow)[] _unculledPositions;
	bool _unculledDirty;

	/// <summary>Shadow views need only the unculled objects that could cast; keep the main view's order in both lists.</summary>
	internal ReadOnlySpan<int> UnculledCandidates( bool shadow )
	{
		if ( Volatile.Read( ref _unculledDirty ) )
		{
			lock ( _unculledCandidates )
			{
				if ( _unculledDirty )
				{
					CompactUnculled( _unculledCandidates, false );
					CompactUnculled( _unculledShadowCandidates, true );
					Volatile.Write( ref _unculledDirty, false );
				}
			}
		}
		return CollectionsMarshal.AsSpan( shadow ? _unculledShadowCandidates : _unculledCandidates );
	}

	void CompactUnculled( List<int> candidates, bool shadow )
	{
		var entries = CollectionsMarshal.AsSpan( candidates );
		var next = 0;
		foreach ( var entry in entries )
		{
			if ( entry < 0 ) continue;
			ref var position = ref _unculledPositions[entry >> 1];
			if ( shadow ) position.Shadow = next;
			else position.Main = next;
			entries[next++] = entry;
		}
		candidates.RemoveRange( next, candidates.Count - next );
	}

	readonly List<Type> _objectTypes = [];

	/// <summary>
	/// All types ever added, in the order of their stable <see cref="ObjectTypeIndices"/>.
	/// </summary>
	internal ReadOnlySpan<Type> ObjectTypes => System.Runtime.InteropServices.CollectionsMarshal.AsSpan( _objectTypes );

	/// <summary>The registered type's index for each entry, in the same order as <see cref="Objects"/>.</summary>
	internal ReadOnlySpan<int> ObjectTypeIndices => _objectTypeIndices.AsSpan( 0, Count );

	// A leaf in the tree, or one of these
	const int NotAdded = -1;
	const int NotInTree = -2;

	/// <summary>
	/// Where static shadow casters changed, so a light's static shadow cache is redrawn when a change reaches it.
	/// </summary>
	internal StaticCasterChanges StaticChanges { get; } = new();

	/// <summary>
	/// The sun and ambient light the world is drawn with.
	/// </summary>
	public SceneLighting Lighting { get; } = new();

	/// <summary>
	/// Optional 3D skybox; null uses this world's 2D sky.
	/// </summary>
	public Skybox3D Skybox3D { get; set; }

	/// <summary>
	/// Probe volumes for <see cref="MeshObject.NeedsLightProbe"/> objects. Insertion order breaks selection ties.
	/// </summary>
	public List<LightProbeVolume> LightProbeVolumes { get; } = [];

	/// <summary>
	/// The probe volumes its views choose from: its own (<see cref="LightProbeVolumes"/>), then those of the worlds it includes
	/// (<see cref="Include"/>) as stand-ins with their number (<see cref="LightProbeVolume.SubWorld"/>), which light only views
	/// drawing them, as native's binner takes the volumes of every world a view renders. Brought up to date by
	/// <see cref="RefreshDrawnVolumes"/> before a render.
	/// </summary>
	internal List<LightProbeVolume> DrawnLightProbeVolumes => drawnVolumes is { Count: > 0 } ? drawnVolumes : LightProbeVolumes;

	List<LightProbeVolume> drawnVolumes;
	readonly Dictionary<(RenderWorld World, LightProbeVolume Volume), (LightProbeVolume StandIn, int Version, uint Seen)> standIns = [];
	uint volumeRefresh;

	/// <summary>
	/// Bring <see cref="DrawnLightProbeVolumes"/> up to date with this world's volumes and its included worlds': stand-ins made
	/// for new ones and copied again when the volume they stand for changed. Main thread, before a render; nothing's made
	/// while nothing changes.
	/// </summary>
	internal void RefreshDrawnVolumes()
	{
		var seen = ++volumeRefresh;
		var live = 0;
		var count = 0;
		for ( int i = 0; i < included.Length; i++ )
		{
			if ( included[i] is not { } other || other.LightProbeVolumes.Count == 0 ) continue;
			if ( drawnVolumes is null ) drawnVolumes = [];
			if ( count == 0 )
			{
				foreach ( var own in LightProbeVolumes ) KeepVolume( count++, own );
			}

			foreach ( var volume in other.LightProbeVolumes )
			{
				ref var held = ref CollectionsMarshal.GetValueRefOrAddDefault( standIns, (other, volume), out var exists );
				if ( !exists )
				{
					held.StandIn = new LightProbeVolume { SourceWorld = other, SubWorld = i + 1 };
				}
				else if ( held.StandIn.SubWorld != i + 1 )
				{
					held.StandIn.SubWorld = i + 1;
				}

				if ( !exists || held.Version != volume.Version )
				{
					held.StandIn.CopyFrom( volume );
					held.Version = volume.Version;
				}
				if ( !exists || held.Seen != seen ) live++;
				held.Seen = seen;
				KeepVolume( count++, held.StandIn );
			}
		}

		if ( drawnVolumes is { } merged && merged.Count > count ) merged.RemoveRange( count, merged.Count - count );
		if ( live == 0 ) standIns.Clear();
		else if ( standIns.Count > live )
		{
			foreach ( var (key, held) in standIns )
				if ( held.Seen != seen ) standIns.Remove( key );
		}
	}

	void KeepVolume( int index, LightProbeVolume volume )
	{
		if ( index == drawnVolumes.Count ) drawnVolumes.Add( volume );
		else if ( !ReferenceEquals( drawnVolumes[index], volume ) ) drawnVolumes[index] = volume;
	}

	/// <summary>
	/// Fog volumes in native order, which determines tint in overlaps. Requires enabled volumetric fog.
	/// </summary>
	public List<FogVolume> FogVolumes { get; } = [];

	/// <summary>
	/// Boxes that hide the world's drawn objects in every view of it (<see cref="CullingBox"/>). A world with any is culled on
	/// the CPU, object by object: its views draw nothing from resident lists.
	/// </summary>
	public List<CullingBox> CullingBoxes { get; } = [];

	CullingBox[] previousCullingBoxes = [];
	int previousCullingBoxCount;
	internal int CullingBoxesRevision { get; private set; }

	/// <summary>Detect changes to the host's mutable culling box list before selecting cached shadows.</summary>
	internal void UpdateCullingBoxesRevision()
	{
		var boxes = CollectionsMarshal.AsSpan( CullingBoxes );
		var same = boxes.Length == previousCullingBoxCount;
		for ( int i = 0; same && i < boxes.Length; i++ )
			same = boxes[i].SameBounds( previousCullingBoxes[i] );
		if ( same ) return;

		if ( previousCullingBoxes.Length < boxes.Length ) Array.Resize( ref previousCullingBoxes, Math.Max( boxes.Length, previousCullingBoxes.Length * 2 ) );
		boxes.CopyTo( previousCullingBoxes );
		previousCullingBoxCount = boxes.Length;
		CullingBoxesRevision++;
	}

	/// <summary>
	/// Number of objects in the world.
	/// </summary>
	public int Count { get; private set; }

	/// <summary>
	/// How many renders of this world are under way (<see cref="RenderSystem.Render(RenderWorld, RenderView, ViewTarget)"/>):
	/// while any is, its objects mustn't change, so a host applies changes before or after.
	/// </summary>
	public int Rendering
	{
		get => Volatile.Read( ref field );
		internal set => Volatile.Write( ref field, value );
	}

	/// <summary>
	/// Whether this world is being rendered, as itself or as a sub-world of another (<see cref="Include"/>): its lighting
	/// mustn't change meanwhile, nor its objects.
	/// </summary>
	public bool InRender
	{
		get
		{
			if ( Rendering > 0 ) return true;
			foreach ( var (host, _) in drawnIn )
			{
				if ( host.Rendering > 0 ) return true;
			}

			return false;
		}
	}

	void RequireIdleWorld()
	{
		if ( InRender ) throw new InvalidOperationException( "Cannot change world membership while it is being rendered." );
	}

	internal ReadOnlySpan<RenderObject> Objects => _objects.AsSpan( 0, Count );
	internal ReadOnlySpan<Vector3> BoundsCenter => _boundsCenters.AsSpan( 0, Count );
	internal ReadOnlySpan<Vector3> BoundsExtents => _boundsExtents.AsSpan( 0, Count );
	internal ReadOnlySpan<Matrix> LocalToWorld => _localToWorld.AsSpan( 0, Count );

	/// <summary>
	/// Each object's sub-world here, by index: 0 for the world's own, else the number a view's <see cref="RenderView.SubWorlds"/>
	/// shows it by - its <see cref="RenderObject.SubWorld"/>, or for another world's object the number <see cref="Include"/> gave
	/// that world.
	/// </summary>
	internal ReadOnlySpan<byte> SubWorlds => _subWorlds.AsSpan( 0, Count );

	/// <summary>
	/// Each object's draw version, by index: a number no other object or change has had, given again whenever something
	/// that decides how the object draws changes (<see cref="DrawChanged"/>), and when it moves to another index. What a
	/// render system keeps of an object between frames is good while the version it was made at is still the object's.
	/// </summary>
	internal ReadOnlySpan<int> DrawVersions => _drawVersions.AsSpan( 0, Count );

	static int s_lastDrawVersion;

	static int NextDrawVersion() => System.Threading.Interlocked.Increment( ref s_lastDrawVersion );

	/// <summary>
	/// Note a change to how an object draws: its mesh, materials, attributes, flags or layers.
	/// </summary>
	internal void DrawChanged( RenderObject obj )
	{
		var index = obj.IndexIn( this );
		if ( index < 0 ) return;
		_drawVersions[index] = NextDrawVersion();
		Changed( index );
	}

	/// <summary>
	/// Counts up at every change to an object in place: how it draws, what its transform entry holds, how it casts, its
	/// lightmap or fragments (<see cref="ChangedAt"/>). Adding and removing objects counts <see cref="Structure"/> instead.
	/// </summary>
	internal long Changes { get; private set; }

	/// <summary>
	/// By index, <see cref="Changes"/> at each object's last change: what keeps something of some objects between frames looks
	/// at only those, and at none while <see cref="Changes"/> hasn't moved.
	/// </summary>
	internal ReadOnlySpan<long> ChangedAt => _changedAt.AsSpan( 0, Count );

	const int ResidentChangeCapacity = 1024;
	int[] residentChanges;

	/// <summary>The number of resident-relevant changes written to this world's bounded journal.</summary>
	internal long ResidentChanges { get; private set; }

	/// <summary>Get changes since a cursor, as two chronological spans when wrapping, or false if no longer retained.</summary>
	internal bool TryGetResidentChanges( long after, out ReadOnlySpan<int> first, out ReadOnlySpan<int> second )
	{
		first = second = default;
		var count = ResidentChanges - after;
		if ( (ulong)count > ResidentChangeCapacity ) return false;
		if ( count == 0 ) return true;
		var start = (int)(after & (ResidentChangeCapacity - 1));
		var split = Math.Min( (int)count, ResidentChangeCapacity - start );
		first = residentChanges.AsSpan( start, split );
		second = residentChanges.AsSpan( 0, (int)count - split );
		return true;
	}

	// Only tagged shadow views need every changed dense slot, including ones that cannot become resident.
	int[] shadowChangedSlots;

	internal bool TryGetShadowChangedSlots( long after, out ReadOnlySpan<int> first, out ReadOnlySpan<int> second )
	{
		first = second = default;
		if ( shadowChangedSlots is null )
		{
			shadowChangedSlots = new int[ResidentChangeCapacity];
			return false;
		}

		var count = Changes - after;
		if ( (ulong)count > ResidentChangeCapacity ) return false;
		var start = (int)(after & (ResidentChangeCapacity - 1));
		var split = Math.Min( (int)count, ResidentChangeCapacity - start );
		first = shadowChangedSlots.AsSpan( start, split );
		second = shadowChangedSlots.AsSpan( 0, (int)count - split );
		return true;
	}

	internal StaticCasterChanges LocalCasterChanges { get; } = new();

	void Changed( int index, bool noteCaster = true )
	{
		if ( shadowChangedSlots is not null ) shadowChangedSlots[(int)(Changes & (ResidentChangeCapacity - 1))] = index;
		if ( noteCaster && _treeLeaves[index] != NotAdded && CastsShadows( _objects[index] ) )
			LocalCasterChanges.Add( _boundsCenters[index], _boundsExtents[index] );
		_changedAt[index] = ++Changes;
		if ( !_objects[index].MayBeResident ) return;
		residentChanges ??= new int[ResidentChangeCapacity];
		residentChanges[(int)(ResidentChanges++ & (ResidentChangeCapacity - 1))] = index;
	}

	/// <summary>
	/// Note a change to an object that moves neither of its versions: an aggregate's lightmap or fragments.
	/// </summary>
	internal void ObjectChanged( RenderObject obj )
	{
		var index = obj.IndexIn( this );
		if ( index >= 0 ) Changed( index );
	}

	/// <summary>
	/// Each object's transform entry version, by index: counts up whenever what its transform entry holds may have changed - its
	/// transform, its bounds or its tint - and when another object takes the index. A render system rewrites an object's kept
	/// entry when this isn't the version it wrote (<see cref="Gpu.TransformBuffer.KeptSlotFor"/>).
	/// </summary>
	internal ReadOnlySpan<int> EntryVersions => _entryVersions.AsSpan( 0, Count );

	/// <summary>
	/// Note a change to what an object's transform entry holds other than its transform: its tint.
	/// </summary>
	internal void EntryChanged( RenderObject obj )
	{
		var index = obj.IndexIn( this );
		if ( index < 0 ) return;
		_entryVersions[index]++;
		Changed( index );
	}

	/// <summary>
	/// Mesh objects whose attributes are read as they draw (<see cref="MeshObject.AttributesFrom"/>): a world without any
	/// skips looking for them.
	/// </summary>
	internal int AttributeSources { get; set; }

	/// <summary>
	/// <see cref="InstancedMeshObject"/>s held: a world without any skips looking for them as the mesh feature prepares a view.
	/// </summary>
	internal int InstancedObjects { get; private set; }

	/// <summary>
	/// Counts up whenever an object is added or removed (so indices may have moved): what keeps a list of some of the
	/// world's objects by index finds out it must look again.
	/// </summary>
	internal int Structure { get; private set; }

	const int RemovedSlotCapacity = 1024;
	int[] removedSlots;
	internal long RemovedSlotChanges { get; private set; }

	/// <summary>Indices invalidated by removal or the last object moving into a removed object's slot.</summary>
	internal bool TryGetRemovedSlots( long after, out ReadOnlySpan<int> first, out ReadOnlySpan<int> second )
	{
		first = second = default;
		var count = RemovedSlotChanges - after;
		if ( (ulong)count > RemovedSlotCapacity ) return false;
		if ( count == 0 ) return true;
		var start = (int)(after & (RemovedSlotCapacity - 1));
		var split = Math.Min( (int)count, RemovedSlotCapacity - start );
		first = removedSlots.AsSpan( start, split );
		second = removedSlots.AsSpan( 0, (int)count - split );
		return true;
	}

	void RecordRemovedSlot( int index )
	{
		removedSlots ??= new int[RemovedSlotCapacity];
		removedSlots[(int)(RemovedSlotChanges++ & (RemovedSlotCapacity - 1))] = index;
	}

	/// <summary>
	/// Counts up whenever an object resident lists may hold by index (<see cref="RenderObject.MayBeResident"/>) is added or
	/// removed, or moves to another index (another object's remove moved it): what keeps a list of the world's aggregates and
	/// meshes by index finds out it must look again. Lights, decals, custom objects (particles, beams) and skinned or morphed
	/// meshes coming and going leave it, so a game spawning effects or toggling a character's clothes every frame doesn't make
	/// the resident lists again every frame.
	/// </summary>
	internal int MeshStructure { get; private set; }

	/// <summary>
	/// Whether resident lists may come to hold an object: every aggregate and instanced mesh, a mesh with a rigid unmorphed
	/// model, and any static overlay (one that isn't resident keeps its render order out by index). A mesh made without its
	/// model becomes one when the model is set (<see cref="RenderObject.MayBeResident"/>).
	/// </summary>
	internal static bool CouldBeResident( RenderObject obj ) => obj is AggregateObject or InstancedMeshObject
		|| obj is MeshObject mesh && (mesh.LayerMatch == LayerMatch.StaticOverlay || mesh.Mesh is { IsSkinned: false } && mesh.MorphSource is null);

	/// <summary>An object here that resident lists couldn't hold now may (<see cref="RenderObject.MayBeResident"/>): they look again.</summary>
	internal void BecameResidentCandidate( RenderObject obj ) => MeshStructure++;

	/// <summary>
	/// Add an object. An object can be in one world at a time; worlds drawing this one as a sub-world (<see cref="Include"/>)
	/// hold it too.
	/// </summary>
	public void Add( RenderObject obj )
	{
		ArgumentNullException.ThrowIfNull( obj );
		if ( obj.World is not null ) throw new InvalidOperationException( "Render object is already in a world" );
		RequireIdleWorld();

		obj.World = this;
		Insert( obj, obj.SubWorld );
		foreach ( var (host, subWorld) in drawnIn ) host.Insert( obj, subWorld );
	}

	/// <summary>
	/// Hold an object at the end of the dense arrays: one of this world's own (its <see cref="RenderObject.World"/> is this), or
	/// one of a world drawn here as sub-world <paramref name="subWorld"/>.
	/// </summary>
	void Insert( RenderObject obj, int subWorld )
	{
		var type = obj.GetType();
		var typeIndex = _objectTypes.IndexOf( type );
		if ( typeIndex < 0 )
		{
			typeIndex = _objectTypes.Count;
			_objectTypes.Add( type );
		}

		if ( Count == _objects.Length )
		{
			var capacity = _objects.Length * 2;
			Array.Resize( ref _objects, capacity );
			Array.Resize( ref _objectTypeIndices, capacity );
			Array.Resize( ref _boundsCenters, capacity );
			Array.Resize( ref _boundsExtents, capacity );
			Array.Resize( ref _localToWorld, capacity );
			Array.Resize( ref _treeLeaves, capacity );
			Array.Resize( ref _drawVersions, capacity );
			Array.Resize( ref _entryVersions, capacity );
			Array.Resize( ref _changedAt, capacity );
			Array.Resize( ref _subWorlds, capacity );
			Array.Resize( ref _dynamicTreeLeaves, capacity );
			Array.Resize( ref _movedStamps, capacity );
			Array.Resize( ref _settleMoves, capacity );
			if ( _unculledPositions is not null ) Array.Resize( ref _unculledPositions, capacity );
		}

		var index = Count++;
		if ( ReferenceEquals( obj.World, this ) ) obj.Index = index;
		else obj.AddHost( this, index );

		Structure++;
		if ( CouldBeResident( obj ) ) obj.MayBeResident = true;
		if ( obj.MayBeResident ) MeshStructure++;
		if ( obj is MeshObject { AttributesFrom: not null } ) AttributeSources++;
		if ( obj is InstancedMeshObject ) InstancedObjects++;
		_objects[index] = obj;
		_objectTypeIndices[index] = typeIndex;
		_subWorlds[index] = (byte)subWorld;
		_treeLeaves[index] = NotAdded;
		_dynamicTreeLeaves[index] = NotAdded;
		_settleMoves[index] = 0;
		_drawVersions[index] = NextDrawVersion();
		_entryVersions[index]++;
		Sync( obj );
	}

	/// <summary>
	/// Remove an object, from the worlds drawing this one as a sub-world too. The last object moves into its slot, so indices
	/// aren't stable across removes.
	/// </summary>
	public void Remove( RenderObject obj )
	{
		ArgumentNullException.ThrowIfNull( obj );
		if ( obj.World != this ) return;
		RequireIdleWorld();

		for ( int i = obj.HostCount - 1; i >= 0; i-- ) obj.HostAt( i ).Delete( obj );
		Delete( obj );
		obj.World = null;
		obj.Index = -1;
		if ( obj is AggregateObject aggregate ) aggregate.NotifyRemoved();
	}

	/// <summary>
	/// Let go of an object held here, the last one moving into its slot.
	/// </summary>
	void Delete( RenderObject obj )
	{
		var index = obj.IndexIn( this );
		if ( index < 0 ) return;

		var last = --Count;
		RecordRemovedSlot( last );
		if ( index != last ) RecordRemovedSlot( index );
		Structure++;
		if ( obj.MayBeResident || (index != last && _objects[last].MayBeResident) ) MeshStructure++;

		if ( obj.IsStatic ) StaticCasterChanged( obj );
		else if ( IsSettledCaster( obj, index ) ) SettledChanges.Add( _boundsCenters[index], _boundsExtents[index] );

		if ( _treeLeaves[index] >= 0 ) Tree.Remove( _treeLeaves[index] );
		else
		{
			var position = _unculledPositions[index];
			_unculledCandidates[position.Main] = -1;
			if ( position.Shadow >= 0 ) _unculledShadowCandidates[position.Shadow] = -1;
			Volatile.Write( ref _unculledDirty, true );
		}
		if ( _dynamicTreeLeaves[index] >= 0 ) DynamicTree.Remove( _dynamicTreeLeaves[index] );
		PendingAnimation.Remove( obj );

		if ( index != last )
		{
			var moved = _objects[last];
			_objects[index] = moved;
			_objectTypeIndices[index] = _objectTypeIndices[last];
			_boundsCenters[index] = _boundsCenters[last];
			_boundsExtents[index] = _boundsExtents[last];
			_localToWorld[index] = _localToWorld[last];
			_subWorlds[index] = _subWorlds[last];
			_treeLeaves[index] = _treeLeaves[last];
			_dynamicTreeLeaves[index] = _dynamicTreeLeaves[last];
			_movedStamps[index] = _movedStamps[last];
			_settleMoves[index] = _settleMoves[last];
			_drawVersions[index] = NextDrawVersion();
			_entryVersions[index]++;
			Changed( index );
			moved.SetIndexIn( this, index );

			if ( _treeLeaves[index] >= 0 ) Tree.SetItem( _treeLeaves[index], index );
			else
			{
				var position = _unculledPositions[last];
				_unculledPositions[index] = position;
				_unculledCandidates[position.Main] = index << 1;
				if ( position.Shadow >= 0 ) _unculledShadowCandidates[position.Shadow] = index << 1;
			}
			if ( _dynamicTreeLeaves[index] >= 0 ) DynamicTree.SetItem( _dynamicTreeLeaves[index], index );
		}

		_objects[last] = null;
		if ( obj is MeshObject { AttributesFrom: not null } ) AttributeSources--;
		if ( obj is InstancedMeshObject ) InstancedObjects--;
		if ( !ReferenceEquals( obj.World, this ) ) obj.RemoveHost( this );
	}

	/// <summary>Whether these worlds can hold the same object references through direct inclusion.</summary>
	internal bool SharesObjectsWith( RenderWorld other )
	{
		if ( this == other || SubWorldOf( other ) != 0 || other.SubWorldOf( this ) != 0 ) return true;
		foreach ( var source in included )
			if ( source is not null && other.SubWorldOf( source ) != 0 ) return true;
		return false;
	}

	/// <summary>
	/// Set one of this world's own objects' sub-world (<see cref="RenderObject.SubWorld"/>).
	/// </summary>
	internal void SetSubWorld( RenderObject obj, int subWorld )
	{
		if ( ReferenceEquals( obj.World, this ) && obj.Index >= 0 ) _subWorlds[obj.Index] = (byte)subWorld;
	}

	// The worlds drawing this one as a sub-world, with the number each gave it, and those this one draws, by number - 1
	readonly List<(RenderWorld Host, int SubWorld)> drawnIn = [];
	readonly RenderWorld[] included = new RenderWorld[MaxSubWorlds];

	/// <summary>
	/// Draw another world's objects in this one's views as a sub-world: this world holds them too (the same objects, kept in
	/// step as they change, come and go), and views of it show them while their <see cref="RenderView.SubWorlds"/> has the
	/// number's bit. Returns the number, the one it has already if it's drawn here, or 0 when this world draws
	/// <see cref="MaxSubWorlds"/> already. Its lighting, probe volumes and fog aren't used: this world's light them.
	/// </summary>
	public int Include( RenderWorld other )
	{
		ArgumentNullException.ThrowIfNull( other );
		if ( other == this ) throw new ArgumentException( "A world can't include itself", nameof( other ) );

		var free = -1;
		for ( int i = 0; i < included.Length; i++ )
		{
			if ( included[i] == other ) return i + 1;
			if ( free < 0 && included[i] is null ) free = i;
		}

		if ( free < 0 ) return 0;
		RequireIdleWorld();
		other.RequireIdleWorld();
		included[free] = other;
		var subWorld = free + 1;
		other.drawnIn.Add( (this, subWorld) );

		// Its own objects, not those of worlds it draws
		foreach ( var obj in other.Objects )
		{
			if ( ReferenceEquals( obj.World, other ) ) Insert( obj, subWorld );
		}

		return subWorld;
	}

	/// <summary>
	/// The number <see cref="Include"/> gave another world here, or 0 when it isn't drawn here.
	/// </summary>
	public int SubWorldOf( RenderWorld other )
	{
		var i = other is null ? -1 : Array.IndexOf( included, other );
		return i < 0 ? 0 : i + 1;
	}

	/// <summary>
	/// Stop drawing a world <see cref="Include"/> drew here: this world lets go of its objects.
	/// </summary>
	public void Exclude( RenderWorld other )
	{
		var i = other is null ? -1 : Array.IndexOf( included, other );
		if ( i < 0 ) return;
		RequireIdleWorld();
		other.RequireIdleWorld();

		included[i] = null;
		other.drawnIn.Remove( (this, i + 1) );
		foreach ( var obj in other.Objects )
		{
			if ( ReferenceEquals( obj.World, other ) ) Delete( obj );
		}
	}

	/// <summary>
	/// Stop drawing this world in every world that includes it, and every world it includes here (<see cref="Include"/>).
	/// </summary>
	public void ExcludeEverywhere()
	{
		RequireIdleWorld();
		foreach ( var other in included ) other?.RequireIdleWorld();
		for ( int i = drawnIn.Count - 1; i >= 0; i-- ) drawnIn[i].Host.Exclude( this );
		foreach ( var other in included )
		{
			if ( other is not null ) Exclude( other );
		}
	}

	/// <summary>
	/// Copy an object's transform and bounds into the dense arrays. Objects call this when they change.
	/// </summary>
	internal void Sync( RenderObject obj )
	{
		obj.GetWorldGeometry( out var matrix, out var center, out var extents );
		Sync( obj, matrix, center, extents );
	}

	internal void Sync( RenderObject obj, in Matrix matrix, in Vector3 center, in Vector3 extents )
	{
		var index = obj.IndexIn( this );
		if ( index < 0 ) return;

		// Set again where it already is (a skinned renderer writes its transform every frame): nothing moved, so no static
		// shadow cache is redrawn for it and a caster that isn't static keeps settling
		if ( _treeLeaves[index] != NotAdded && _localToWorld[index].Equals( matrix ) && _boundsCenters[index].Equals( center ) && _boundsExtents[index].Equals( extents ) )
			return;

		// A static caster that was already here leaves its old place too
		var logged = obj.IsStatic && CastsShadows( obj );
		if ( logged && _treeLeaves[index] != NotAdded ) StaticChanges.Add( _boundsCenters[index], _boundsExtents[index] );

		// So does a settled one, which is drawn every frame again from now
		var settled = !obj.IsStatic && _treeLeaves[index] != NotAdded && IsSettledCaster( obj, index );
		if ( settled ) SettledChanges.Add( _boundsCenters[index], _boundsExtents[index] );
		Moved( index, settled );

		_localToWorld[index] = matrix;
		_entryVersions[index]++;
		Changed( index, noteCaster: false );

		_boundsCenters[index] = center;
		_boundsExtents[index] = extents;
		if ( CastsShadows( obj ) ) LocalCasterChanges.Add( center, extents );
		if ( logged ) StaticChanges.Add( center, extents, removes: false );
		if ( settled ) SettledChanges.Add( center, extents, removes: false );

		var leaf = _treeLeaves[index];
		if ( leaf >= 0 ) Tree.Move( leaf, center - extents, center + extents );
		else if ( leaf == NotAdded && obj.SizeCulled ) _treeLeaves[index] = Tree.Add( center - extents, center + extents, index );
		else if ( leaf == NotAdded )
		{
			_treeLeaves[index] = NotInTree;
			_unculledPositions ??= new (int, int)[_objects.Length];
			var caster = CastsShadows( obj );
			_unculledPositions[index] = (_unculledCandidates.Count, caster ? _unculledShadowCandidates.Count : -1);
			_unculledCandidates.Add( index << 1 );
			if ( caster ) _unculledShadowCandidates.Add( index << 1 );
		}

		SyncDynamic( obj, noteCaster: false );
	}

	/// <summary>Transform an AABB without transforming its eight corners.</summary>
	internal static void TransformBounds( in Matrix matrix, in BBox local, out Vector3 center, out Vector3 extents )
	{
		center = matrix.Transform( local.Center );
		var half = local.Size * 0.5f;
		extents = new Vector3(
			MathF.Abs( matrix.M11 ) * half.x + MathF.Abs( matrix.M21 ) * half.y + MathF.Abs( matrix.M31 ) * half.z,
			MathF.Abs( matrix.M12 ) * half.x + MathF.Abs( matrix.M22 ) * half.y + MathF.Abs( matrix.M32 ) * half.z,
			MathF.Abs( matrix.M13 ) * half.x + MathF.Abs( matrix.M23 ) * half.y + MathF.Abs( matrix.M33 ) * half.z );
	}

	/// <summary>
	/// Keep an object in <see cref="DynamicTree"/> while it's in <see cref="Tree"/> and not static, at its current bounds.
	/// </summary>
	internal void SyncDynamic( RenderObject obj, bool noteCaster = true )
	{
		MovedVersion++;
		var index = obj.IndexIn( this );
		if ( index < 0 ) return;
		if ( noteCaster && CastsShadows( obj ) ) LocalCasterChanges.Add( _boundsCenters[index], _boundsExtents[index] );
		var leaf = _dynamicTreeLeaves[index];
		// A set: a load adds many objects sharing a surface still compiling, and they all resolve together
		if ( obj.AnimationPending ) PendingAnimation.Add( obj );
		else PendingAnimation.Remove( obj );

		var wanted = _treeLeaves[index] >= 0 && !obj.CachesAsStatic;

		if ( !wanted )
		{
			if ( leaf >= 0 ) DynamicTree.Remove( leaf );
			_dynamicTreeLeaves[index] = NotAdded;
			return;
		}

		var center = _boundsCenters[index];
		var extents = _boundsExtents[index];
		if ( leaf >= 0 ) DynamicTree.Move( leaf, center - extents, center + extents );
		else _dynamicTreeLeaves[index] = leaf = DynamicTree.Add( center - extents, center + extents, index );
		UpdateCasterState( index, leaf );
	}

	/// <summary>
	/// Note a change to how a static caster casts, or to whether it's static, where it is now.
	/// </summary>
	internal void StaticCasterChanged( RenderObject obj )
	{
		var index = obj.IndexIn( this );
		if ( index < 0 ) return;
		Changed( index );
		if ( CastsShadows( obj ) ) StaticChanges.Add( _boundsCenters[index], _boundsExtents[index] );
	}

	/// <summary>
	/// Note a change to how a caster casts: a static one's in <see cref="StaticChanges"/>, a settled one's in
	/// <see cref="SettledChanges"/>, and any that isn't static starts settling again.
	/// </summary>
	internal void CasterChanged( RenderObject obj )
	{
		if ( obj.IsStatic )
		{
			StaticCasterChanged( obj );
			return;
		}

		var index = obj.IndexIn( this );
		if ( index < 0 ) return;
		var settled = IsSettledCaster( obj, index );
		if ( settled ) SettledChanges.Add( _boundsCenters[index], _boundsExtents[index] );
		Moved( index, settled );
	}

	/// <summary>
	/// An object that isn't static moved or changed now: it settles again <see cref="Shadows.SettledCasters.Seconds"/> from
	/// now, or, if it has moved after settling too often, <see cref="Shadows.SettledCasters.RestlessSeconds"/>. A restless one
	/// that stayed put that long starts over.
	/// </summary>
	void Moved( int index, bool wasSettled )
	{
		MovedVersion++;
		if ( wasSettled && (_movedStamps[index] & Shadows.SettledCasters.Restless) != 0 ) _settleMoves[index] = 0;
		if ( wasSettled && _settleMoves[index] < byte.MaxValue ) _settleMoves[index]++;
		var restless = _settleMoves[index] >= Shadows.SettledCasters.MaxSettles ? Shadows.SettledCasters.Restless : 0;
		_movedStamps[index] = Shadows.SettledCasters.Now | restless;
		if ( _dynamicTreeLeaves[index] >= 0 ) UpdateCasterState( index, _dynamicTreeLeaves[index] );
		Changed( index );
	}

	void UpdateCasterState( int index, int leaf )
	{
		var obj = _objects[index];
		var caster = CastsShadows( obj );
		var alwaysLive = obj.AnimatesVertices || (obj is CustomObject && !obj.IsStatic);
		DynamicTree.SetCasterState( leaf, caster ? _movedStamps[index] : 0, caster && alwaysLive );
	}

	/// <summary>
	/// A caster that isn't static and counts as settled now.
	/// </summary>
	bool IsSettledCaster( RenderObject obj, int index ) => Shadows.SettledCasters.Settled( _movedStamps[index] ) && CastsShadows( obj );

	/// <summary>
	/// Lights, environment maps and decals never draw into shadow maps.
	/// </summary>
	static bool CastsShadows( RenderObject obj ) => obj is not (LightObject or EnvMapObject or DecalObject);

	internal static Matrix ToMatrix( in Transform transform ) => Matrix.FromTransform( transform );
}
