using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Borealis.Shadows;

/// <summary>
/// ShadowMapper works out a view's shadows: which lights get shadow maps, at what size, which ones re-render
/// this frame, how the sun's cascades fit the view, and the GPU data the lighting shaders read.
///
/// It doesn't render anything itself - it asks its <see cref="Renderer"/> for each shadow view. Its settings come
/// from <see cref="RenderHost.Shadows"/>, and its frames from <see cref="RenderHost.FrameCount"/>.
/// </summary>
internal partial class ShadowMapper
{
	/// <summary>
	/// A mapper for <paramref name="owner"/> (its render system), drawing into <paramref name="host"/>'s device's shared
	/// maps. Without them, the current host's, for itself.
	/// </summary>
	internal ShadowMapper( RenderHost host = null, object owner = null )
	{
		Host = host ?? RenderHost.Current;
		Owner = owner ?? this;
		cache = Host.Device.ShadowCache;
		cache.Join( Owner );
		Limits = ShadowLimits.Of( Host.Shadows );
	}

	/// <summary>
	/// The host's shadow settings as this view began (<see cref="InitForView"/>).
	/// </summary>
	internal ShadowLimits Limits { get; private set; }

	/// <summary>
	/// The host whose settings and frames it goes by.
	/// </summary>
	internal RenderHost Host { get; }

	/// <summary>
	/// What it draws for, a render system: the maps it used stay in <see cref="Cache"/> until every one that used them has left
	/// (<see cref="Leave"/>).
	/// </summary>
	internal object Owner { get; }

	readonly ShadowCache cache;

	/// <summary>
	/// The maps it shares with its device's other mappers.
	/// </summary>
	internal ShadowCache Cache => cache;

	/// <summary>
	/// It's done: the maps only its owner used are freed now.
	/// </summary>
	internal void Leave() => cache.Leave( Owner );

	ShadowLimits Settings => Limits;

	int MaxShadows => Settings.MaxShadows;
	int MaxResolution => Settings.MaxResolution;
	internal int ShadowFilter => Settings.Filter;
	int MaxCascades => Settings.MaxCascades;
	int MaxCascadeResolution => Settings.MaxCascadeResolution;
	float CascadeDistance => Settings.CascadeDistance;
	bool CSMEnabled => Settings.CascadesEnabled;
	internal bool LocalShadowsEnabled => Settings.LocalEnabled;
	int ShadowDepthBias => Settings.DepthBias;
	float ShadowSlopeScale => Settings.SlopeScale;
	float SizeCullThreshold => Settings.SizeCullThreshold;

	ulong FrameCount => Host.FrameCount;

	internal const uint InvalidShadowIndex = 0xFFFFFFFF;

	// Absolute upper limits, no harm in increasing these
	internal const int ProjectedShadowBufferSize = 512;
	internal const int ProjectedCubeShadowBufferSize = 256;

	const int ResolutionShrinkFrames = 4;
	const float ResolutionShrinkFraction = 0.8f;

	int ShadowsAllocated { get; set; }

	/// <summary>
	/// Renders the shadow views this mapper asks for.
	/// </summary>
	internal IShadowRenderer Renderer { get; set; }

	/// <summary>
	/// The view the shadows are for - set before asking for any.
	/// </summary>
	internal ShadowViewInfo View;

	/// <summary>
	/// Whether the view's shadows are a cube capture's (<see cref="RenderView.Capture"/>), which leaves casters out that other
	/// views keep (<see cref="RenderObject.HiddenInCaptures"/>, <see cref="RenderObject.Overlay"/>): a local light's maps for
	/// captures are kept apart from its maps for other views.
	/// </summary>
	internal bool ForCapture { get; set; }

	/// <summary>
	/// The shadow map behind each entry in <see cref="GPUProjectedShadows"/>, <see cref="GPUProjectedCubeShadows"/>
	/// and the sun's cascades, so their bindless indices can be filled in once the textures exist
	/// (<see cref="ResolveTextureIndices"/>).
	/// </summary>
	readonly List<ShadowMap> ProjectedShadowMaps = new();
	readonly List<ShadowMap> ProjectedCubeShadowMaps = new();
	readonly ShadowMap[] CascadeShadowMaps = new ShadowMap[4];
	int CascadeShadowMapCount;

	/// <summary>
	/// The cache entry behind each spot shadow, then each point shadow, of this view - for the shadow map debug view.
	/// </summary>
	readonly List<LightEntry> SpotEntries = new();
	readonly List<LightEntry> PointEntries = new();

	/// <summary>
	/// The cache entries this view drew, which aren't drawn until its frame is submitted (<see cref="Abandon"/>).
	/// </summary>
	readonly List<LightEntry> Drawn = new();

	/// <summary>
	/// This view's cascades.
	/// </summary>
	internal ReadOnlySpan<ShadowMap> Cascades => CascadeShadowMaps.AsSpan( 0, CascadeShadowMapCount );

	/// <summary>
	/// This view's spot light shadows' cache entries, in <see cref="ProjectedShadowData"/> order.
	/// </summary>
	internal List<LightEntry> SpotShadows => SpotEntries;

	/// <summary>
	/// This view's point light shadows' cache entries, in <see cref="ProjectedCubeShadowData"/> order.
	/// </summary>
	internal List<LightEntry> PointShadows => PointEntries;

	/// <summary>
	/// Start a view: evict stale shadow maps, and clear the last view's shadows.
	/// </summary>
	internal void InitForView()
	{
		// The settings this view goes by; evict stale shadow maps and clean the texture pool
		Limits = ShadowLimits.Of( Host.Shadows );
		cache.Update( FrameCount, Limits.MaxUpdatesPerFrame, Limits.MaxResolution, Limits.MaxResidentMegabytes * 1024L * 1024 );

		// Reset all our lists
		GPUProjectedShadows.Clear();
		GPUProjectedCubeShadows.Clear();
		ProjectedShadowMaps.Clear();
		ProjectedCubeShadowMaps.Clear();
		SpotEntries.Clear();
		PointEntries.Clear();
		Drawn.Clear();
		CascadeShadowMapCount = 0;
		FarCacheMap = null;
		GPUDirectionalLightData.CascadeCount = 0;
		GPUDirectionalLightData.Flags = 0;
		GPUDirectionalLightData.ShadowMaskTextureIndex = 0;
		ShadowsAllocated = 0;
	}

	/// <summary>
	/// Whether this view's frame chose its shadow maps and hasn't been submitted yet. A child view rendered meanwhile, from the
	/// middle of its recording, is submitted before it, so it can't use the maps this frame draws (<see cref="DrawnInFlight"/>).
	/// </summary>
	internal bool InFlight;

	/// <summary>
	/// Whether another view's frame, not submitted yet, drew this map this frame: this one draws it again, into the same texture,
	/// at the same resolution, so the other's commands keep theirs.
	/// </summary>
	bool DrawnInFlight( LightEntry entry ) => entry.RenderedFrame == FrameCount && entry.DrawnBy is { InFlight: true } by && by != this;

	/// <summary>
	/// The view's frame was never submitted: the maps it drew, and the static caches it drew into them, were never drawn
	/// after all. They're drawn again the next time they're used, and nothing reuses its cascades.
	/// </summary>
	internal void Abandon()
	{
		InFlight = false;
		foreach ( var entry in Drawn )
		{
			// Never drawn: what it counted against the budget goes back
			cache.Spend( -entry.Charged.Faces, -entry.Charged.Texels );
			entry.Charged = default;
			entry.RenderedFrame = 0;
			if ( entry.StaticRenderedFrame != FrameCount ) continue;

			cache.Release( entry.StaticCache, entry.CurrentResolution, entry.IsCube );
			entry.StaticCache = null;
			entry.StaticRenderedFrame = 0;
		}

		Drawn.Clear();
		if ( cache.LastCascades.Mapper == this ) cache.LastCascades = default;
		AbandonFarCascades();
	}

	/// <summary>
	/// Fill in each shadow's bindless texture index, creating any textures that don't exist yet. Before the
	/// shadow data goes to the GPU.
	/// </summary>
	internal unsafe void ResolveTextureIndices()
	{
		var projected = CollectionsMarshal.AsSpan( GPUProjectedShadows );
		for ( int i = 0; i < projected.Length; i++ )
			projected[i].ShadowMapTextureIndex = ProjectedShadowMaps[i].Texture.BindlessIndex;

		var cubes = CollectionsMarshal.AsSpan( GPUProjectedCubeShadows );
		for ( int i = 0; i < cubes.Length; i++ )
			cubes[i].ShadowMapTextureCubeIndex = (uint)ProjectedCubeShadowMaps[i].Texture.BindlessIndex;

		for ( int i = 0; i < CascadeShadowMapCount; i++ )
			GPUDirectionalLightData.ShadowMapIndex[i] = CascadeShadowMaps[i].Texture.BindlessIndex;
	}

	/// <summary>
	/// This view's spot light shadows, as the <c>ProjectedShadows</c> buffer holds them.
	/// </summary>
	internal ReadOnlySpan<GPUProjectedShadow> ProjectedShadowData => CollectionsMarshal.AsSpan( GPUProjectedShadows );

	/// <summary>
	/// This view's point light shadows, as the <c>ProjectedCubeShadows</c> buffer holds them.
	/// </summary>
	internal ReadOnlySpan<GPUProjectedCubeShadow> ProjectedCubeShadowData => CollectionsMarshal.AsSpan( GPUProjectedCubeShadows );

	/// <summary>
	/// The sun and its cascades, as <c>DirectionalLightCB</c> holds them.
	/// </summary>
	internal ref GPUDirectionalLight DirectionalLightData => ref GPUDirectionalLightData;

	public class LightEntry
	{
		/// <summary>
		/// The light this is for, held weakly like the <see cref="ShadowCache.Lights"/> key.
		/// </summary>
		internal WeakReference<object> Light;

		/// <summary>
		/// The render systems that drew it (<see cref="Owner"/>): it's freed once they've all left the cache.
		/// </summary>
		internal readonly List<object> Users = new( 1 );

		public float LastFrame;

		/// <summary>
		/// The light's static casters, but a baked light's, and the casters settled when it was drawn
		/// (<see cref="SettledCasters"/>): copied into <see cref="ShadowMap"/> each update, which draws the rest on top.
		/// </summary>
		public ShadowMap StaticCache;
		public ShadowMap ShadowMap;
		public float ScreenSize;
		public int CurrentResolution;
		internal float RequestedSize;
		internal int UndersizedFrames;
		public bool IsCube;
		public string DebugName;
		internal string StaticCacheName;
		public int CachedTransformVersion;

		/// <summary>
		/// The <see cref="SettledCasters"/> stamp the light last moved or changed shape at, or was first seen: once it's old
		/// enough to count as settled, the light keeps a static cache like a static one (<see cref="WantsCache"/>).
		/// </summary>
		public ulong MovedStamp;

		// The light as it was last seen, for the debug overlay
		public ShadowLightType Type;
		public Vector3 Position;
		internal Rotation Rotation;
		public float Radius;
		public float Bias;
		internal float Hardness;
		internal bool Baked;
		internal int CullingBoxesRevision;
		internal (int Depth, float Slope) RasterBias;
		public float ConeOuter;

		// Shadow maps don't depend on the camera: rendered at most once per engine frame, shared by every view that
		// frame (cube faces, mirrors, VR eyes), and time sliced across frames. 0 = never rendered, must render.
		public ulong RenderedFrame;
		public ulong UsedFrame;

		/// <summary>
		/// The frame <see cref="StaticCache"/> rendered in.
		/// </summary>
		public ulong StaticRenderedFrame;

		/// <summary>
		/// When <see cref="StaticCache"/> was drawn.
		/// </summary>
		public float StaticDrawnAt;

		/// <summary>
		/// The <see cref="SettledCasters"/> stamps <see cref="StaticCache"/> was drawn at: casters that moved after them are drawn
		/// on top each update.
		/// </summary>
		public ulong SettledStamp, RestlessStamp;

		/// <summary>
		/// The casters its last update drew on top of <see cref="StaticCache"/> that have settled since: drawn again, the cache
		/// would hold them.
		/// </summary>
		internal readonly CasterCount NewlySettled = new();

		/// <summary>
		/// The mapper whose view last drew the map.
		/// </summary>
		internal ShadowMapper DrawnBy;

		/// <summary>Whether the light was static when last asked for (<see cref="ShadowLight.Static"/>).</summary>
		internal bool StaticLight;
		internal StaticCasterChanges SettledChanges;
		internal uint DirtyCacheFaces, StaleCacheFaces;

		/// <summary>
		/// Whether the light keeps a cache now: an update without one draws it too, which the update
		/// budget counts (<see cref="ShadowCache.Update"/>).
		/// </summary>
		internal bool WantsCache => StaticLight || SettledCasters.Settled( MovedStamp );

		/// <summary>Whether its map was ever drawn: a new light's first draw waits for room in the budget, unless it fills the screen.</summary>
		internal bool EverDrawn;

		/// <summary>Its age and rank within that tier for this frame's update budget.</summary>
		internal ulong Age;
		internal float Priority;
		internal int ScheduleOrder;

		internal uint AllFaces => IsCube ? 63u : 1u;
		internal int UpdateFaces => (IsCube ? 6 : 1) + BitOperations.PopCount( CacheFaces( this, inFlight: false ) );

		/// <summary>The texels <see cref="UpdateFaces"/> cover.</summary>
		internal long UpdateTexels => (long)UpdateFaces * CurrentResolution * CurrentResolution;

		/// <summary>What a scheduled update holds back of the frame's budget until it draws (<see cref="ShadowCache.Reserved"/>).</summary>
		internal (int Faces, long Texels) Reserved;

		/// <summary>What this frame's draw of it counted against the budget, given back if its frame is abandoned.</summary>
		internal (int Faces, long Texels) Charged;

		/// <summary>
		/// The world's <see cref="StaticCasterChanges.Revision"/> <see cref="StaticCache"/> is up to date with.
		/// </summary>
		public long StaticRevision;

		/// <summary>
		/// The world's <see cref="RenderWorld.SettledChanges"/> revision <see cref="StaticCache"/> is up to date with.
		/// </summary>
		public long SettledRevision;

		/// <summary>
		/// The tags of the views this map is for: it holds the casters they show.
		/// </summary>
		internal uint[] RenderTags, ExcludeTags;

		/// <summary>
		/// The sub-worlds of the views this map is for, whose casters it holds too.
		/// </summary>
		internal ulong SubWorlds;

		/// <summary>
		/// The world whose casters this map holds, by its static caster changes (<see cref="RenderWorld.StaticChanges"/>, one per
		/// world): a light shared by two worlds keeps a map for each.
		/// </summary>
		internal StaticCasterChanges WorldChanges;

		/// <summary>Whether this map is for cube captures (<see cref="ForCapture"/>).</summary>
		internal bool Capture;

		/// <summary>
		/// The same light's map for views with other tags.
		/// </summary>
		internal LightEntry NextFilter;
		public bool Scheduled;
		internal GPUProjectedShadow Projected;
		internal GPUProjectedCubeShadow Cube;
	}

	/// <summary>
	/// Shadow maps by light, of the current host's device's cache, for tests.
	/// </summary>
	internal static ConditionalWeakTable<object, LightEntry> Lights => ShadowCache.OfCurrent?.Lights;

	/// <summary>
	/// Get or create the cache entry for a light seen through <see cref="View"/>'s tags, handling resolution changes and
	/// dropping the static cache if the light moved or a static caster it reaches changed.
	/// </summary>
	LightEntry GetOrCreateCacheEntry( in ShadowLight light, bool isCube, float flScreenSize )
	{
		// A map holds the casters its view shows: its world's (a light can be in more than one), through its tags and
		// sub-worlds, and without those cube captures leave out. Views that differ in any of these keep maps of their own
		var renderTags = View.RenderTags ?? [];
		uint[] excludeTags = View.IgnoreLocalExcludeTags ? [] : View.ExcludeTags ?? [];
		cache.Lights.TryGetValue( light.Key, out var first );
		var entry = first;
		while ( entry is not null && !(entry.WorldChanges == light.StaticChanges && entry.Capture == ForCapture
			&& SameTags( entry.RenderTags, renderTags ) && SameTags( entry.ExcludeTags, excludeTags ) && entry.SubWorlds == View.SubWorlds) )
			entry = entry.NextFilter;

		// Screen size already measures a linear fraction of the viewport edge.
		float linearSize = flScreenSize * Math.Max( View.ViewportSize.x, View.ViewportSize.y );
		var frame = FrameCount;
		float previousSize = 0;
		if ( entry is not null )
		{
			if ( entry.UsedFrame == frame )
			{
				linearSize = Math.Max( entry.RequestedSize, linearSize );
			}
			else if ( entry.UsedFrame == frame - 1 )
			{
				previousSize = entry.RequestedSize;
				entry.UndersizedFrames = previousSize < entry.CurrentResolution * ResolutionShrinkFraction
					? Math.Min( entry.UndersizedFrames + 1, ResolutionShrinkFrames )
					: 0;
			}
			else
			{
				entry.UndersizedFrames = 0;
			}
		}

		float requestedSize = Math.Max( previousSize, linearSize );
		int desiredResolution = GetDesiredResolution( requestedSize );

		if ( entry is null )
		{
			ShadowMap map;
			while ( (map = cache.Acquire( desiredResolution, isCube, LocalShadowDepthFormat )) is null )
			{
				if ( desiredResolution <= 128 ) return null;
				desiredResolution = Math.Max( desiredResolution / 2, 128 );
			}

			entry = new()
			{
				Light = new WeakReference<object>( light.Key ),
				ShadowMap = map,
				CurrentResolution = desiredResolution,
				IsCube = isCube,
				DebugName = $"{light.Key}_Shadow",
				RenderTags = renderTags.Length == 0 ? [] : (uint[])renderTags.Clone(),
				ExcludeTags = excludeTags.Length == 0 ? [] : (uint[])excludeTags.Clone(),
				SubWorlds = View.SubWorlds,
				WorldChanges = light.StaticChanges,
				Capture = ForCapture,
				MovedStamp = SettledCasters.Now,
			};
			entry.StaticCacheName = $"{entry.DebugName}_StaticCache";

			if ( first is null )
			{
				cache.Lights.AddOrUpdate( light.Key, entry );
			}
			else
			{
				entry.NextFilter = first.NextFilter;
				first.NextFilter = entry;
			}

			cache.Entries.Add( entry );
		}
		else if ( entry.Type != light.Type || entry.Radius != light.Radius || (light.Type == ShadowLightType.Spot && entry.ConeOuter != light.ConeOuter) )
		{
			ShadowMap replacement = null;
			if ( entry.IsCube != isCube )
			{
				replacement = cache.Acquire( entry.CurrentResolution, isCube, LocalShadowDepthFormat );
				if ( replacement is null ) return null;
			}

			// A new kind, radius or cone is a new projection, which neither the map nor its static cache hold yet
			entry.MovedStamp = SettledCasters.Now;
			cache.Release( entry.StaticCache, entry.CurrentResolution, entry.IsCube );
			entry.StaticCache = null;
			entry.RenderedFrame = 0;

			if ( replacement is not null )
			{
				cache.Release( entry.ShadowMap, entry.CurrentResolution, entry.IsCube );
				entry.ShadowMap = replacement;
				entry.IsCube = isCube;
			}
		}

		if ( !entry.Users.Contains( Owner ) ) entry.Users.Add( Owner );
		entry.Type = light.Type;
		entry.Position = light.Position;
		entry.Rotation = light.Rotation;
		entry.SettledChanges = light.SettledChanges;
		entry.Radius = light.Radius;
		entry.Bias = light.Bias;
		entry.Hardness = 1.0f + light.Hardness * 4.0f;
		entry.ConeOuter = light.ConeOuter;

		entry.ScreenSize = entry.UsedFrame == frame ? Math.Max( entry.ScreenSize, flScreenSize ) : flScreenSize;
		entry.RequestedSize = linearSize;

		if ( desiredResolution < entry.CurrentResolution )
		{
			bool hold = entry.CurrentResolution <= MaxResolution
				&& (entry.UndersizedFrames < ResolutionShrinkFrames || requestedSize >= entry.CurrentResolution * ResolutionShrinkFraction);
			if ( hold || entry.RenderedFrame == frame ) desiredResolution = entry.CurrentResolution;
		}

		// A map it has keeps serving at its size until this frame's budget has room to draw the new one (a camera cut changes
		// many lights' sizes at once), priced as it'll be: a resize drops the cache, which is drawn again with it. Nor does it
		// grow without room for its new map. The old map stays reserved while it is pooled.
		if ( entry.CurrentResolution != desiredResolution && entry.EverDrawn && entry.RenderedFrame != 0 && entry.CurrentResolution <= MaxResolution )
		{
			// Its turn in the schedule held its share back already; otherwise it needs room left this frame
			entry.StaticLight = light.Static;
			var faces = (entry.IsCube ? 6 : 1) * (entry.WantsCache ? 2 : 1);
			if ( !entry.Scheduled && !cache.HasRoomFor( faces, (long)faces * desiredResolution * desiredResolution ) )
				desiredResolution = entry.CurrentResolution;
		}

		if ( entry.CurrentResolution != desiredResolution && !DrawnInFlight( entry )
			&& cache.Acquire( desiredResolution, isCube, LocalShadowDepthFormat ) is { } resized )
		{
			cache.Release( entry.ShadowMap, entry.CurrentResolution, entry.IsCube );
			cache.Release( entry.StaticCache, entry.CurrentResolution, entry.IsCube );
			entry.ShadowMap = resized;
			entry.StaticCache = null;
			entry.CurrentResolution = desiredResolution;
			entry.UndersizedFrames = 0;
			entry.RenderedFrame = 0;
		}

		// The static cache is only valid for the transform it was rendered at, and a moved light must re-render
		if ( entry.CachedTransformVersion != light.TransformVersion )
		{
			entry.CachedTransformVersion = light.TransformVersion;
			entry.MovedStamp = SettledCasters.Now;
			cache.Release( entry.StaticCache, entry.CurrentResolution, entry.IsCube );
			entry.StaticCache = null;
			entry.RenderedFrame = 0;
		}

		var rasterBias = (ShadowDepthBias, ShadowSlopeScale);
		if ( entry.Baked != light.Baked || entry.CullingBoxesRevision != View.CullingBoxesRevision || entry.RasterBias != rasterBias )
		{
			DropCache( entry );
			entry.Baked = light.Baked;
			entry.CullingBoxesRevision = View.CullingBoxesRevision;
			entry.RasterBias = rasterBias;
		}

		RefreshCasterChanges( entry );

		return entry;
	}

	internal static void RefreshCasterChanges( LightEntry entry )
	{
		if ( entry.StaticCache is null ) return;
		var changes = entry.WorldChanges;
		var settled = entry.SettledChanges;
		var staticChanged = !entry.Baked && changes is not null && entry.StaticRevision != changes.Revision;
		var settledChanged = settled is not null && entry.SettledRevision != settled.Revision;
		if ( !staticChanged && !settledChanged ) return;
		Rotation? spot = entry.IsCube ? null : entry.Rotation;
		var range = StaticCasterChanges.CornerDistance( entry.Radius, entry.IsCube ? 45f : entry.ConeOuter );
		if ( staticChanged )
		{
			var (dirty, stale) = changes.Faces( entry.StaticRevision, entry.Position, range, spot, entry.ConeOuter, entry.IsCube );
			entry.DirtyCacheFaces |= dirty;
			entry.StaleCacheFaces |= stale;
			entry.StaticRevision = changes.Revision;
		}

		if ( settledChanged )
		{
			var (dirty, stale) = settled.Faces( entry.SettledRevision, entry.Position, range, spot, entry.ConeOuter, entry.IsCube );
			entry.DirtyCacheFaces |= dirty;
			entry.StaleCacheFaces |= stale;
			entry.SettledRevision = settled.Revision;
		}
	}

	/// <summary>
	/// Drop an entry's cache, which no longer holds what's there: it's drawn again with the map, now.
	/// </summary>
	void DropCache( LightEntry entry )
	{
		cache.Release( entry.StaticCache, entry.CurrentResolution, entry.IsCube );
		entry.StaticCache = null;
		entry.RenderedFrame = 0;
	}

	/// <summary>The static depth faces to redraw. Only full fills can advance the shared settling stamps.</summary>
	static uint CacheFaces( LightEntry entry, bool inFlight, ulong frame = 0 )
	{
		if ( inFlight && entry.StaticCache is not null && entry.StaticRenderedFrame == frame ) return entry.AllFaces;
		if ( entry.StaticCache is not null && entry.StaleCacheFaces != 0 ) return entry.DirtyCacheFaces;
		if ( !entry.WantsCache ) return 0;
		return entry.StaticCache is null || HasNewlySettled( entry ) ? entry.AllFaces : entry.DirtyCacheFaces;
	}

	uint StaticFacesThisUpdate( LightEntry entry, bool inFlight )
	{
		var faces = CacheFaces( entry, inFlight, FrameCount );
		if ( faces == 0 || inFlight || !entry.EverDrawn || entry.StaticCache is null ) return faces;
		// An unpriced addition may wait, but a stale silhouette must stop being sampled immediately.
		var total = (entry.IsCube ? 6 : 1) + BitOperations.PopCount( faces );
		var texels = (long)total * entry.CurrentResolution * entry.CurrentResolution;
		if ( entry.Reserved.Faces >= total && entry.Reserved.Texels >= texels ) return faces;
		return cache.HasRoomFor( total, texels, entry ) ? faces : entry.StaleCacheFaces;
	}

	static bool HasNewlySettled( LightEntry entry )
		=> entry.NewlySettled.Value > 0 && RealTime.Now - entry.StaticDrawnAt >= SettledCasters.Seconds;

	/// <summary>
	/// Make <paramref name="view"/> draw the light's cache, made if it has none: its static casters, but a baked light's,
	/// whose lightmaps hold them, and the casters settled now.
	/// </summary>
	bool TryToCache( in ShadowLight light, LightEntry entry, ref ShadowViewDesc view, uint faces )
	{
		entry.StaticCache ??= cache.Acquire( entry.CurrentResolution, entry.IsCube, LocalShadowDepthFormat );
		if ( entry.StaticCache is null ) return false;
		view.Name = entry.StaticCacheName;
		view.Target = entry.StaticCache;
		view.StaticFilter = light.Baked ? StaticFilter.SettledNoStatic : StaticFilter.Settled;
		if ( faces == entry.AllFaces )
		{
			entry.SettledStamp = SettledCasters.Stamp;
			entry.RestlessStamp = SettledCasters.RestlessStamp;
			entry.StaticDrawnAt = RealTime.Now;
		}
		view.SettledStamp = entry.SettledStamp;
		view.RestlessStamp = entry.RestlessStamp;
		entry.StaticRenderedFrame = FrameCount;
		entry.StaticRevision = light.StaticChanges?.Revision ?? 0;
		entry.SettledRevision = light.SettledChanges?.Revision ?? 0;
		entry.DirtyCacheFaces &= ~faces;
		entry.StaleCacheFaces &= ~faces;
		return true;
	}

	/// <summary>
	/// Make <paramref name="view"/> draw the light's map: a copy of its cache with the casters it doesn't hold on top, counting
	/// those that have settled since; without one, every caster, but a baked light's static ones.
	/// </summary>
	static void ToMap( in ShadowLight light, LightEntry entry, ref ShadowViewDesc view )
	{
		view.Target = entry.ShadowMap;
		view.CachedStatic = entry.StaticCache;
		if ( entry.StaticCache is null )
		{
			view.StaticFilter = light.Baked ? StaticFilter.NoStatic : StaticFilter.Any;
			return;
		}

		view.StaticFilter = StaticFilter.Unsettled;
		view.SettledStamp = entry.SettledStamp;
		view.RestlessStamp = entry.RestlessStamp;
		entry.NewlySettled.Value = 0;
		view.NewlySettled = entry.NewlySettled;
	}

	/// <summary>
	/// Whether two tag sets hold the same tags, in any order.
	/// </summary>
	static bool SameTags( uint[] a, uint[] b )
	{
		a ??= [];
		b ??= [];
		if ( a == b ) return true;
		if ( a.Length != b.Length ) return false;

		foreach ( var tag in a )
		{
			if ( Array.IndexOf( b, tag ) < 0 ) return false;
		}

		return true;
	}

	/// <summary>
	/// <see cref="ShadowCache.Update"/> for the current host's device, in its frame.
	/// </summary>
	public static void Update() => ShadowCache.OfCurrent?.UpdateFor( RenderHost.Current );

	/// <summary>
	/// <see cref="ShadowCache.Reset"/> for the current host's device: for tests, so one test's lights going stale can't be
	/// evicted in the middle of another's.
	/// </summary>
	internal static void ResetCache() => ShadowCache.OfCurrent?.Reset();

	/// <summary>
	/// Called when a light is removed from the scene. Returns its shadow maps to the pool of the current host's device.
	/// </summary>
	public static void OnLightRemoved( object light ) => ShadowCache.OfCurrent?.OnLightRemoved( light );

	/// <summary>
	/// Scale for rasterizer depth bias. Uses texel-to-depth ratio (tanθ / res),
	/// same idea as CSM Width/Far — not world-space texel size.
	/// Normalized so a 45° half-angle map at BiasScaleReferenceResolution is 1.0.
	/// </summary>
	static float ComputeBiasScale( float halfAngleDegrees, int resolution )
	{
		const int BiasScaleReferenceResolution = 1024;

		// (tanθ / resolution) / (tan45° / referenceRes).
		// Cap at 1: scaling *up* for low-res/wide cones only detaches shadows (peter-panning).
		return Math.Min( 1f, MathF.Tan( halfAngleDegrees * MathF.PI / 180f )
			* BiasScaleReferenceResolution
			/ Math.Max( resolution, 1 ) );
	}

	/// <summary>
	/// <paramref name="worldToShadow"/>, as a shadow lookup reads it (row vectors: <c>mul( float4( p, 1 ), m )</c>), with
	/// <paramref name="bias"/> added to the depth it compares: z/w + bias, as the sun's lookups add theirs
	/// (<c>Light.ShadowBias</c>). In the matrix, so the shaders' records and every compiled shader reading them stay as they are.
	/// </summary>
	internal static Matrix WithCompareBias( Matrix worldToShadow, float bias )
	{
		if ( bias == 0 ) return worldToShadow;
		ref var m = ref worldToShadow._numerics;
		m.M31 += bias * m.M41;
		m.M32 += bias * m.M42;
		m.M33 += bias * m.M43;
		m.M34 += bias * m.M44;
		return worldToShadow;
	}

	// A map still in flight must be drawn again for the view submitting first, and one without contents (new, moved,
	// resized) now. Otherwise it updates when it's scheduled, which reserved its share of the budget: a light filling the
	// screen ranks high there, but waits its turn like any other, so it can't hold every other map back
	bool ReusesLocalMap( in ShadowLight light, LightEntry entry, out bool inFlight )
	{
		inFlight = DrawnInFlight( entry );
		if ( inFlight || entry.StaleCacheFaces != 0 ) return false;
		if ( entry.RenderedFrame == FrameCount ) return true;
		if ( entry.RenderedFrame == 0 ) return false;
		if ( entry.Scheduled && entry.StaticCache is { } source && entry.DirtyCacheFaces == 0 && !HasNewlySettled( entry )
			&& Renderer.KeepsLocalStaticMap( entry.ShadowMap, source, light ) )
		{
			cache.Unreserve( entry );
			entry.RenderedFrame = FrameCount;
			return true;
		}
		return !entry.Scheduled;
	}

	ShadowViewDesc LocalView( in ShadowLight light, LightEntry entry, float halfAngle )
	{
		var bias = ComputeBiasScale( halfAngle, entry.CurrentResolution );
		return new ShadowViewDesc
		{
			Name = entry.DebugName,
			Position = light.Position,
			Rotation = light.Rotation,
			FieldOfView = 2.0f * halfAngle,
			ZNear = 1.0f,
			ZFar = light.Radius,
			Resolution = entry.CurrentResolution,
			DepthBias = (int)(ShadowDepthBias * bias),
			SlopeScaledDepthBias = ShadowSlopeScale * bias,
		};
	}

	/// <summary>
	/// Whether a light's map waits for a later frame: a new one that doesn't fill the screen, when this frame's budget has no
	/// room left for it (<see cref="ShadowCache.HasRoomFor"/>). It's lit unshadowed meanwhile, and the next frame's schedule
	/// takes it first (<see cref="ShadowCache.Update"/>). One the light had before, moved or resized, is drawn now, so no light
	/// that had a shadow loses it.
	/// </summary>
	bool Waits( in ShadowLight light, LightEntry entry )
	{
		entry.StaticLight = light.Static;
		if ( entry.EverDrawn || entry.Scheduled || entry.ScreenSize >= 1f || cache.HasRoomFor( entry.UpdateFaces, entry.UpdateTexels ) ) return false;

		// Kept while it waits, as a light that's used is, and next frame's schedule takes it: never drawn, it goes first
		entry.LastFrame = RealTime.Now;
		entry.UsedFrame = FrameCount;
		Denied = ShadowDenial.Waiting;
		return true;
	}

	/// <summary>
	/// The light's map was drawn this frame, <paramref name="faces"/> faces of it with its cache's: counted against the budget.
	/// </summary>
	/// <summary>
	/// <paramref name="faces"/> of the map this view drew into <paramref name="map"/> weren't drawn after all (its cache's copy was
	/// kept): what they counted against the budget goes back.
	/// </summary>
	internal void Refund( ShadowMap map, int faces )
	{
		foreach ( var entry in Drawn )
		{
			if ( entry.ShadowMap != map ) continue;
			var texels = (long)faces * entry.CurrentResolution * entry.CurrentResolution;
			cache.Spend( -faces, -texels );
			entry.Charged = (entry.Charged.Faces - faces, entry.Charged.Texels - texels);
			return;
		}
	}

	void MarkLocalMapDrawn( LightEntry entry, int faces )
	{
		var texels = (long)faces * entry.CurrentResolution * entry.CurrentResolution;
		cache.Unreserve( entry );
		cache.Spend( faces, texels );
		entry.Charged = (faces, texels);
		entry.EverDrawn = true;
		entry.RenderedFrame = FrameCount;
		entry.DrawnBy = this;
		Drawn.Add( entry );
	}

	/// <summary>
	/// Why the last light asked for (<see cref="FindOrCreateShadowMaps"/>, <see cref="FindOrCreateExtraSunShadow"/>) got no
	/// map, and the resolution of the one it got, or 0: for the editor's inspector (<see cref="ShadowReport"/>).
	/// </summary>
	internal ShadowDenial Denied;
	internal int Granted;

	void UseLocalMap( LightEntry entry )
	{
		Granted = entry.CurrentResolution;
		ShadowsAllocated++;
		entry.LastFrame = RealTime.Now;
		entry.UsedFrame = FrameCount;
	}

	int GetDesiredResolution( float linearSize )
	{
		// Round down to nearest power of two
		int desiredSize = 1 << BitOperations.Log2( (uint)Math.Max( linearSize, 1 ) );

		return Math.Clamp( desiredSize, 128, MaxResolution );
	}

	/// <summary>
	/// Find a cached shadow map or create a new one for a local light and the current <see cref="View"/>.
	/// Returns an index to the shadow maps structured buffer
	/// </summary>
	internal uint FindOrCreateShadowMaps( in ShadowLight light, float flScreenSize )
	{
		(Denied, Granted) = (ShadowDenial.None, 0);
		if ( !LocalShadowsEnabled )
		{
			Denied = ShadowDenial.QualityOff;
			return InvalidShadowIndex;
		}

		// Unified shadow budget — reject if we've hit the limit
		if ( ShadowsAllocated >= MaxShadows )
		{
			Denied = ShadowDenial.Budget;
			return InvalidShadowIndex;
		}

		// Reflections without shadows don't wait on this frame's shadow maps
		if ( View.NoShadows )
			return InvalidShadowIndex;

		return light.Type switch
		{
			ShadowLightType.Spot => FindOrCreateProjectedShadowMap( light, flScreenSize ),
			ShadowLightType.Point => FindOrCreateProjectedCubeShadowMap( light, flScreenSize ),
			_ => InvalidShadowIndex
		};
	}

	internal void DoDirectionalLight( in ShadowLight light )
	{
		if ( CSMEnabled )
			FindOrCreateDirectionalShadowMaps( light );

		// Lighting must stay current even without shadows or when cached cascades are reused.
		GPUDirectionalLightData.Enabled = true;
		GPUDirectionalLightData.Color = new Vector4( light.Color, light.FogStrength );
		GPUDirectionalLightData.Direction = new Vector4( light.Direction, 0 );
	}
}
