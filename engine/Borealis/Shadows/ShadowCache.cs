using System.Runtime.CompilerServices;

namespace Borealis.Shadows;

/// <summary>
/// The shadow maps a device's render systems share: each light's maps (<see cref="ShadowMapper.LightEntry"/>), the pool
/// of maps no light holds, each camera's cached far cascade, and the last cascade set, which views in one frame reuse.
/// Views rendered in one frame share it, so a light seen by several cameras is drawn once. Each map's textures are the
/// device's (<see cref="GpuDevice.ShadowCache"/>), so another device's renderers never draw with them.
///
/// Every render system that draws with it joins it (<see cref="Join"/>) and leaves when it's disposed
/// (<see cref="Leave"/>): what only it used is freed then, and everything once the last one has left.
/// </summary>
internal sealed class ShadowCache
{
	/// <summary>
	/// How long a texture sits unused in the cache before being evicted and returned to the pool.
	/// </summary>
	const float CacheEvictionTime = 2.0f;

	/// <summary>
	/// How long a texture sits unused in the pool before being disposed.
	/// </summary>
	const float PoolDisposeTime = 10.0f;

	struct PooledTexture
	{
		public ShadowMap Texture;
		public float ReturnedAt;
	}

	record struct PoolKey( int Resolution, bool IsCube, TextureFormat Format );

	readonly Dictionary<PoolKey, Queue<PooledTexture>> texturePool = new();
	readonly List<object> users = new();
	static readonly Comparison<ShadowMapper.LightEntry> byPriority = ( a, b ) =>
	{
		bool aStale = a.Age >= StaleFrames, bStale = b.Age >= StaleFrames;
		if ( aStale != bStale ) return aStale ? -1 : 1;
		var order = aStale ? b.Age.CompareTo( a.Age ) : b.Priority.CompareTo( a.Priority );
		return order != 0 ? order : a.ScheduleOrder.CompareTo( b.ScheduleOrder );
	};

	/// <summary>
	/// Count the update budget in lights, as it was, rather than faces and texels, and draw new lights' maps at once: for
	/// comparisons (borealislab <c>-shadow-light-budget</c>).
	/// </summary>
	internal static bool CountsLights { get; set; }

	/// <summary>
	/// Each frame's local shadow budget: <see cref="ShadowSettings.MaxUpdatesPerFrame"/> point lights' worth of faces, 6 each,
	/// and of texels at <see cref="ShadowSettings.MaxResolution"/>. Every local face drawn counts against it - updates that wait
	/// their turn, ones that can't (moved and resized lights, and lights filling the screen) and cache fills - and what a
	/// frame draws past it is taken from the frames after (<see cref="Debt"/>).
	/// </summary>
	internal (int Faces, long Texels) Budget { get; private set; }

	/// <summary>The local faces and texels drawn so far this frame (<see cref="Spend"/>).</summary>
	internal (int Faces, long Texels) Spent { get; private set; }

	/// <summary>What frames before this drew past the budget, which this one's updates that can wait leave room for.</summary>
	internal (int Faces, long Texels) Debt { get; private set; }

	/// <summary>What this frame's scheduled updates hold back of the budget until they draw (<see cref="Unreserve"/>).</summary>
	internal (int Faces, long Texels) Reserved { get; private set; }

	/// <summary>
	/// The bytes of its device's shadow map textures now, counted as each is made and freed (<see cref="ShadowMap.Bytes"/>):
	/// lights' maps, caches and pool, far caches, cascade and extra sun targets.
	/// </summary>
	internal long ResidentBytes => System.Threading.Interlocked.Read( ref Device.ShadowMapBytes );

	/// <summary>The budget for allocated and selected shadow depth maps, including lazy targets. Zero is unlimited.</summary>
	internal long MaxResidentBytes { get; private set; }

	internal bool OverBytes( long more ) => MaxResidentBytes > 0
		&& System.Threading.Interlocked.Read( ref Device.ShadowMapReservedBytes ) + more > MaxResidentBytes;

	bool OverBytesAfterRetirement( long more )
		=> OverBytes( more - System.Threading.Interlocked.Read( ref Device.ShadowMapRetiringBytes ) );

	/// <summary>Release idle maps before admitting an allocation. Existing targets can always be reused.</summary>
	internal bool TryFitBytes( long more )
	{
		if ( more <= 0 ) return true;
		foreach ( var queue in texturePool.Values )
			while ( queue.Count > 0 && OverBytesAfterRetirement( more ) )
				queue.Dequeue().Texture.Dispose();

		return !OverBytes( more );
	}

	/// <summary>Count local faces drawn this frame against the budget; negative for faces counted that weren't drawn after all.</summary>
	internal void Spend( int faces, long texels ) => Spent = (Spent.Faces + faces, Spent.Texels + texels);

	/// <summary>A scheduled update drew, or won't: what it held back of the budget goes back.</summary>
	internal void Unreserve( ShadowMapper.LightEntry entry )
	{
		Reserved = (Reserved.Faces - entry.Reserved.Faces, Reserved.Texels - entry.Reserved.Texels);
		entry.Reserved = default;
	}

	/// <summary>
	/// Whether a light new to the frame (a first map, a resize) fits in what's left of this frame's budget after what's drawn
	/// and what scheduled updates hold back. The first of a frame with nothing held back always does, so after a camera cut or
	/// a load new lights come in a few a frame, in the order views ask for them (biggest on screen first).
	/// </summary>
	internal bool HasRoomFor( int faces, long texels, ShadowMapper.LightEntry scheduled = null )
	{
		// No budget (none waits its turn for an update) holds back no new light either
		var held = scheduled?.Reserved ?? default;
		if ( CountsLights || Budget.Faces == 0 || (Spent.Faces == 0 && Reserved.Faces == held.Faces) ) return true;
		return Spent.Faces + Reserved.Faces - held.Faces + faces <= Budget.Faces - Debt.Faces
			&& Spent.Texels + Reserved.Texels - held.Texels + texels <= Budget.Texels - Debt.Texels;
	}

	/// <summary>
	/// A cache whose maps are <paramref name="device"/>'s.
	/// </summary>
	internal ShadowCache( GpuDevice device )
	{
		Device = device;
	}

	/// <summary>
	/// The current host's device's cache, or null without a device: for tests, tools and the bridge, which have one device.
	/// </summary>
	internal static ShadowCache OfCurrent => RenderHost.Current.DeviceIfAny?.ShadowCache;

	/// <summary>
	/// The device its maps' textures are made on.
	/// </summary>
	internal GpuDevice Device { get; }

	/// <summary>
	/// The host frame <see cref="Update"/> last ran in.
	/// </summary>
	internal ulong FrameStamp { get; private set; }

	/// <summary>
	/// Shadow maps by light: the first of its maps, each for views with different tags (<see cref="ShadowMapper.LightEntry.NextFilter"/>).
	/// </summary>
	internal readonly ConditionalWeakTable<object, ShadowMapper.LightEntry> Lights = new();

	/// <summary>
	/// Every entry in <see cref="Lights"/>, to walk each frame without allocating an enumerator.
	/// </summary>
	internal readonly List<ShadowMapper.LightEntry> Entries = new();

	readonly List<ShadowMapper.LightEntry> schedule = new();

	/// <summary>
	/// Each camera's cached far cascade.
	/// </summary>
	internal readonly List<ShadowMapper.FarCascade> FarCascades = new();

	/// <summary>
	/// <see cref="ShadowMapper.FreezeFarCascade"/>'s cache and the view it was drawn for.
	/// </summary>
	internal ShadowMap FrozenFarMap;
	internal ShadowViewDesc FrozenFarView;

	/// <summary>
	/// The last cascade set drawn, which other views of its frame reuse. A single slot: two worlds with suns interleaving views
	/// in one frame draw their own.
	/// </summary>
	internal ShadowMapper.CascadeCache LastCascades;
	internal readonly ShadowMap[] LastCascadeMaps = new ShadowMap[4];

	/// <summary>
	/// How many render systems draw with it.
	/// </summary>
	internal int Users => users.Count;

	/// <summary>Frames a map waits before it goes first, ordered by exact integer age.</summary>
	internal const ulong StaleFrames = 30;

	/// <summary>
	/// <paramref name="user"/> draws with the cache from now on, until it <see cref="Leave"/>s.
	/// </summary>
	internal void Join( object user )
	{
		if ( !users.Contains( user ) ) users.Add( user );
	}

	/// <summary>
	/// <paramref name="user"/> is done with the cache: the maps only it used are freed now, and with it the last user,
	/// every map (<see cref="Clear"/>).
	/// </summary>
	internal void Leave( object user )
	{
		if ( !users.Remove( user ) ) return;
		if ( users.Count == 0 )
		{
			Clear();
			return;
		}

		for ( int i = Entries.Count - 1; i >= 0; i-- )
		{
			var entry = Entries[i];
			if ( entry.DrawnBy?.Owner == user ) entry.DrawnBy = null;
			if ( !entry.Users.Remove( user ) || entry.Users.Count > 0 ) continue;

			entry.ShadowMap?.Dispose();
			entry.StaticCache?.Dispose();
			entry.ShadowMap = entry.StaticCache = null;
			if ( entry.Light.TryGetTarget( out var light ) ) Unlink( light, entry );
			Entries[i] = Entries[^1];
			Entries.RemoveAt( Entries.Count - 1 );
		}

		for ( int i = FarCascades.Count - 1; i >= 0; i-- )
		{
			var far = FarCascades[i];
			if ( far.DrawnBy?.Owner == user ) far.DrawnBy = null;
			if ( !far.Users.Remove( user ) || far.Users.Count > 0 ) continue;

			far.Cache?.Dispose();
			FarCascades.RemoveAt( i );
		}

		if ( LastCascades.Mapper?.Owner == user ) ForgetCascades();

		// What sits in the pool is idle already
		foreach ( var queue in texturePool.Values )
		{
			while ( queue.Count > 0 ) queue.Dequeue().Texture?.Dispose();
		}
	}

	/// <summary>
	/// A map from the pool, or a new one.
	/// </summary>
	internal ShadowMap Acquire( int resolution, bool isCube, TextureFormat format )
	{
		if ( texturePool.TryGetValue( new PoolKey( resolution, isCube, format ), out var queue ) && queue.Count > 0 )
			return queue.Dequeue().Texture;

		return TryFitBytes( ShadowMap.BytesFor( resolution, isCube, format ) ) ? new ShadowMap( Device, resolution, isCube, format ) : null;
	}

	/// <summary>
	/// Give a map back to the pool.
	/// </summary>
	internal void Release( ShadowMap texture, int resolution, bool isCube )
	{
		if ( texture is null )
			return;

		var key = new PoolKey( resolution, isCube, texture.Format );
		if ( !texturePool.TryGetValue( key, out var queue ) )
		{
			queue = new Queue<PooledTexture>();
			texturePool[key] = queue;
		}

		queue.Enqueue( new PooledTexture { Texture = texture, ReturnedAt = RealTime.Now } );
	}

	/// <summary>
	/// Take an entry out of its light's list in <see cref="Lights"/>.
	/// </summary>
	internal void Unlink( object light, ShadowMapper.LightEntry entry )
	{
		if ( !Lights.TryGetValue( light, out var first ) ) return;

		if ( first == entry )
		{
			if ( entry.NextFilter is null ) Lights.Remove( light );
			else Lights.AddOrUpdate( light, entry.NextFilter );
			return;
		}

		for ( var previous = first; previous is not null; previous = previous.NextFilter )
		{
			if ( previous.NextFilter != entry ) continue;
			previous.NextFilter = entry.NextFilter;
			return;
		}
	}

	/// <summary>
	/// Once a host frame (<paramref name="frame"/>): evict shadow maps from lights that haven't been rendered recently,
	/// dispose pooled textures that have sat idle for too long, and pick the <paramref name="maxUpdates"/> lights that
	/// update this frame.
	/// </summary>
	internal void Update( ulong frame, int maxUpdates, int maxResolution = 1024, long maxResidentBytes = 0 )
	{
		// Once per engine frame, not per view
		if ( FrameStamp == frame )
			return;

		// What the last frame drew past its budget is paid back from this one's, a few frames' worth at most. Texels go half as
		// far as faces at the largest size: as many faces of maps half that size or less, half as many at full size
		MaxResidentBytes = maxResidentBytes;
		var budget = (Faces: maxUpdates * 6, Texels: maxUpdates * 6L * maxResolution * maxResolution / 2);
		Debt = (Math.Clamp( Debt.Faces + Spent.Faces - Budget.Faces, 0, 3 * budget.Faces ), Math.Clamp( Debt.Texels + Spent.Texels - Budget.Texels, 0, 3 * budget.Texels ));
		Budget = budget;
		Spent = default;

		FrameStamp = frame;
		float now = RealTime.Now;
		SettledCasters.Tick( now );
		EvictFarCascades( now );

		// Evict stale cache entries, and those whose light is gone
		for ( int i = Entries.Count - 1; i >= 0; i-- )
		{
			var entry = Entries[i];
			var alive = entry.Light.TryGetTarget( out var light );
			if ( alive && now - entry.LastFrame < CacheEvictionTime )
				continue;

			Release( entry.StaticCache, entry.CurrentResolution, entry.IsCube );
			Release( entry.ShadowMap, entry.CurrentResolution, entry.IsCube );
			entry.ShadowMap = null;
			entry.StaticCache = null;
			if ( alive ) Unlink( light, entry );

			Entries[i] = Entries[^1];
			Entries.RemoveAt( Entries.Count - 1 );
		}

		// Dispose pooled textures that have been idle for too long, and while the maps hold more than the cap, idle ones first
		foreach ( var kvp in texturePool )
		{
			var queue = kvp.Value;
			while ( queue.Count > 0 && (now - queue.Peek().ReturnedAt >= PoolDisposeTime || OverBytesAfterRetirement( 0 )) )
			{
				queue.Dequeue().Texture?.Dispose();
			}
		}

		// Time slicing: the update budget goes to the lights that have waited longest, weighted by screen size,
		// so big lights refresh often and small ones still get a turn. What's left of it after the debt goes to updates in
		// that order while they fit, each counted as the faces and texels it draws, its cache's too when that's due
		// Scheduled updates reserve their share up front, so lights new to the frame only take what's left (HasRoomFor)
		schedule.Clear();
		Reserved = default;
		foreach ( var entry in Entries )
		{
			entry.Scheduled = false;
			entry.Reserved = default;
			if ( entry.UsedFrame != FrameStamp - 1 ) continue;
			ShadowMapper.RefreshCasterChanges( entry );
			entry.Age = FrameStamp - entry.RenderedFrame;
			entry.Priority = entry.Age >= StaleFrames ? 0.0f : entry.Age * MathF.Exp( 6f * entry.ScreenSize );
			entry.ScheduleOrder = schedule.Count;
			schedule.Add( entry );
		}

		schedule.Sort( byPriority );
		var (faces, texels) = (Budget.Faces - Debt.Faces, Budget.Texels - Debt.Texels);
		for ( int i = 0, taken = 0; i < schedule.Count; i++ )
		{
			var entry = schedule[i];
			if ( CountsLights )
			{
				entry.Scheduled = i < maxUpdates;
				continue;
			}

			// The first always updates, whatever the debt, so the stalest map (or a map bigger than the budget) gets its turn. No
			// budget at all schedules none: only new, moved and resized lights update
			var (costFaces, costTexels) = (entry.UpdateFaces, entry.UpdateTexels);
			if ( Budget.Faces == 0 || (taken > 0 && (costFaces > faces || costTexels > texels)) ) continue;
			entry.Scheduled = true;
			entry.Reserved = (costFaces, costTexels);
			Reserved = (Reserved.Faces + costFaces, Reserved.Texels + costTexels);
			taken++;
			(faces, texels) = (faces - costFaces, texels - costTexels);
		}
	}

	/// <summary>
	/// <see cref="Update"/> with <paramref name="host"/>'s frame and settings.
	/// </summary>
	internal void UpdateFor( RenderHost host ) => Update( host.FrameCount, host.Shadows.MaxUpdatesPerFrame, host.Shadows.MaxResolution, host.Shadows.MaxResidentMegabytes * 1024L * 1024 );

	/// <summary>
	/// <see cref="Clear"/>, and start the settled casters' clock again: when the renderer shuts down, and for tests, so one
	/// test's lights going stale can't be evicted in the middle of another's.
	/// </summary>
	internal void Reset()
	{
		Clear();
		SettledCasters.Reset();
	}

	/// <summary>
	/// Drop every cached shadow map and pooled texture, and what the cache keeps of the views and lights that drew them.
	/// </summary>
	internal void Clear()
	{
		foreach ( var entry in Entries )
		{
			entry.ShadowMap?.Dispose();
			entry.StaticCache?.Dispose();
			if ( entry.Light.TryGetTarget( out var light ) ) Lights.Remove( light );
		}

		foreach ( var queue in texturePool.Values )
		{
			while ( queue.Count > 0 )
				queue.Dequeue().Texture?.Dispose();
		}

		Entries.Clear();
		schedule.Clear();
		FrameStamp = 0;
		(Spent, Debt, Reserved) = (default, default, default);
		ForgetCascades();
		FrozenFarMap?.Dispose();
		FrozenFarMap = null;
		FrozenFarView = default;
		foreach ( var far in FarCascades ) far.Cache?.Dispose();
		FarCascades.Clear();
	}

	/// <summary>
	/// Called when a light is removed from the scene. Returns its shadow map to the pool.
	/// </summary>
	internal void OnLightRemoved( object light )
	{
		if ( !Lights.TryGetValue( light, out var first ) )
			return;

		for ( var entry = first; entry is not null; entry = entry.NextFilter )
		{
			Release( entry.ShadowMap, entry.CurrentResolution, entry.IsCube );
			entry.ShadowMap = null;
			Release( entry.StaticCache, entry.CurrentResolution, entry.IsCube );
			entry.StaticCache = null;
			Entries.Remove( entry );
		}

		Lights.Remove( light );
	}

	/// <summary>
	/// Let go of the last cascade set once its frame (<paramref name="frame"/> is now) has passed: it's reused only within its
	/// frame, and it keeps the mapper that drew it (its render system, and that system's world's objects) and the sun. With
	/// nothing rendering, a closed game's world stayed behind it.
	/// </summary>
	internal void ForgetStaleCascades( ulong frame )
	{
		// Cached far cascades keep their maps, but not the mapper that last drew one, which matters only within its frame
		foreach ( var far in FarCascades )
		{
			if ( far.DrawnFrame != frame ) far.DrawnBy = null;
		}

		if ( LastCascades.Mapper is null || LastCascades.Frame == frame ) return;
		ForgetCascades();
	}

	/// <summary>
	/// Forget the last cascade set.
	/// </summary>
	internal void ForgetCascades()
	{
		LastCascades = default;
		Array.Clear( LastCascadeMaps );
	}

	/// <summary>
	/// Drop the caches of cameras that are gone or haven't drawn for a while.
	/// </summary>
	void EvictFarCascades( float now )
	{
		for ( int i = FarCascades.Count - 1; i >= 0; i-- )
		{
			var far = FarCascades[i];
			if ( far.Camera.TryGetTarget( out _ ) && now - far.LastUsed < ShadowMapper.FarCacheEvictionTime ) continue;

			far.Cache?.Dispose();
			FarCascades.RemoveAt( i );
		}
	}
}
