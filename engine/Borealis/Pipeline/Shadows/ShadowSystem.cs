using System.Runtime.InteropServices;

namespace Borealis.Shadows;

/// <summary>
/// Renders the views <see cref="ShadowMapper"/> asks for, with its policy: resolution, cascades, caching and time slicing.
/// Each requested shadow view becomes a culled depth <see cref="ViewPass"/>.
/// </summary>
internal sealed class ShadowSystem : IShadowRenderer, IDisposable
{
	public const int MaxCascades = 4;

	static readonly StringToken ProjectedShadowsName = new( "ProjectedShadows" );
	static readonly StringToken ProjectedCubeShadowsName = new( "ProjectedCubeShadows" );
	static readonly StringToken ShadowFilterQualityName = new( "ShadowFilterQuality" );
	static readonly StringToken ViewConstantsName = new( "PerViewConstantBuffer_t" );

	readonly RenderSystem system;
	readonly ShadowMapper mapper;
	readonly List<ViewPass> passes = new();

	/// <summary>
	/// Stable map/face pooling preserves list capacity across time-sliced updates.
	/// </summary>
	readonly Dictionary<(ShadowMap Map, int Slice, int Region), ViewPass> passPool = new();

	readonly ShadowMap[] cascadeTargets = new ShadowMap[MaxCascades];
	readonly ShadowMap[] extraSunTargets = new ShadowMap[SceneLighting.MaxExtraSuns];
	readonly List<ShadowMap> targets = new();

	// Group shared queries after all views are known, then cull chunks in parallel.
	readonly List<int> groupStarts = new();
	readonly List<int> chunkStarts = new();
	List<int>[] chunkCandidates = [];

	/// <summary>
	/// The most jobs the shadow views are culled in.
	/// </summary>
	static readonly int MaxCullJobs = Math.Clamp( Environment.ProcessorCount - 1, 1, 8 );

	/// <summary>
	/// Minimum view count that amortizes worker overhead.
	/// </summary>
	const int MinParallelCullViews = 16;

	/// <summary>
	/// Large worlds justify parallel culling even with few views.
	/// </summary>
	const int MinParallelCullObjects = 2000;

	readonly UploadRing<ShadowMapper.GPUProjectedShadow> projectedRing = new( "Borealis projected shadows" );
	readonly UploadRing<ShadowMapper.GPUProjectedCubeShadow> cubeRing = new( "Borealis cube shadows" );

	// The view being prepared - the mapper calls back into RenderShadowView in the middle of Prepare
	RenderWorld world;
	ViewPass main;

	/// <summary>The main view's sun shadow views' receiver masks this frame (<see cref="ShadowReceiverMasks"/>); null until a frame makes one.</summary>
	internal ShadowReceiverMasks ReceiverMasks => receiverMasks;
	ShadowReceiverMasks receiverMasks;
	int featureCount;

	public ShadowSystem( RenderSystem system )
	{
		this.system = system;
		mapper = new ShadowMapper( system.Host, system ) { Renderer = this };
	}

	/// <summary>
	/// This frame's shadow views, in the order they're drawn. A map that's cached this frame has none.
	/// </summary>
	public ReadOnlySpan<ViewPass> Passes => CollectionsMarshal.AsSpan( passes );

	/// <summary>
	/// The <see cref="Passes"/> the frame draws, after <see cref="PreparePasses"/>: all but those that would leave their maps
	/// as they are (<see cref="KeepUnchangedMaps"/>).
	/// </summary>
	public ReadOnlySpan<ViewPass> Drawn => CollectionsMarshal.AsSpan( drawn );

	readonly List<ViewPass> drawn = new();

	/// <summary>
	/// What a cascade's map holds after the view that last drew it, and the map's version its tiles were made from.
	/// </summary>
	struct CascadeContents
	{
		public ShadowMap Map;

		/// <summary>The map's version once this system last drew it: one that moved since was drawn by another (<see cref="Shared"/>).</summary>
		public ulong MapVersion;

		/// <summary>
		/// The view drew no casters: the map holds only what it started from, a clear or <see cref="Source"/> copied in.
		/// </summary>
		public bool Plain;
		public ShadowMap Source;
		public ulong SourceVersion;
		public Vector2Int Offset;

		public ulong TilesVersion;
	}

	readonly CascadeContents[] cascadeContents = new CascadeContents[MaxCascades];

	// The cascades whose views were left out this frame, a bit each
	uint keptCascades;

	/// <summary>
	/// Which faces hold the source's static depth alone, and the caster environment when they were last checked.
	/// </summary>
	readonly record struct CopiedCache( ShadowMap Source, ulong SourceVersion, ShadowMap.FaceVersions SourceFaces, ulong Version, uint PlainFaces,
		StaticCasterChanges World, long LocalRevision, int Structure, bool Animate, float SizeThreshold );

	readonly Dictionary<ShadowMap, CopiedCache> copiedCaches = new();

	public bool KeepsLocalStaticMap( ShadowMap map, ShadowMap source, in ShadowLight light )
	{
		if ( !copiedCaches.TryGetValue( map, out var held ) || held.Source != source
			|| held.Version != map.Version || held.SourceVersion != source.Version || held.PlainFaces != (map.IsCube ? 63u : 1u)
			|| !ReferenceEquals( held.World, world.LocalCasterChanges ) || held.Structure != world.Structure
			|| held.Animate != system.Host.Shadows.AnimatedCasters || held.SizeThreshold != SizeCull.LocalTexels )
			return false;

		var changes = world.LocalCasterChanges;
		Rotation? spot = map.IsCube ? null : light.Rotation;
		var range = StaticCasterChanges.CornerDistance( light.Radius, map.IsCube ? 45f : light.ConeOuter );
		if ( changes.Faces( held.LocalRevision, light.Position, range, spot, light.ConeOuter ).Dirty != 0 ) return false;
		copiedCaches[map] = held with { LocalRevision = changes.Revision };
		return true;
	}

	static BBox? CasterBounds( RenderWorld world )
	{
		var bounds = world.Tree.Bounds;
		var centers = world.BoundsCenter;
		var extents = world.BoundsExtents;
		foreach ( var candidate in world.UnculledCandidates( shadow: true ) )
		{
			var index = candidate >> 1;
			if ( world.Objects[index] is CustomObject { CastShadows: false } ) continue;
			var center = centers[index];
			var half = extents[index];
			var min = center - half;
			var max = center + half;
			// When authored bounds are absent, the candidate's stored center still participates in the cascade fit.
			bounds = bounds is { } held
				? new BBox( Vector3.Min( held.Mins, min ), Vector3.Max( held.Maxs, max ) )
				: new BBox( min, max );
		}
		return bounds;
	}

	/// <summary>The sun's constants, cascades and all, for <c>DirectionalLightCB</c>.</summary>
	public ref readonly GPUDirectionalLight Directional => ref mapper.DirectionalLightData;

	/// <summary>The spot lights' and extra suns' shadows, as <c>ProjectedShadows</c> holds them - for the tests.</summary>
	internal ReadOnlySpan<ShadowMapper.GPUProjectedShadow> ProjectedShadows => mapper.ProjectedShadowData;

	/// <summary>The point lights' shadows, as <c>ProjectedCubeShadows</c> holds them - for the tests.</summary>
	internal ReadOnlySpan<ShadowMapper.GPUProjectedCubeShadow> CubeShadows => mapper.ProjectedCubeShadowData;

	/// <summary>
	/// Choose this frame's shadow views after main-view light packing, on the main thread, as the shadow mapper makes
	/// shadow maps. Then <see cref="BeginCull"/> and <see cref="PreparePasses"/>. Skybox suns have no cascades.
	/// </summary>
	public void Select( RenderWorld world, ViewPass main, LightBinnerFeature lightBinner, int featureCount, bool enabled, bool skybox = false, bool readsShadowsOffSurfaces = false )
	{
		this.world = world;
		world.UpdateCullingBoxesRevision();
		this.main = main;
		this.featureCount = featureCount;
		passes.Clear();
		drawn.Clear();
		receiverMasks ??= ShadowReceiverMasks.Enabled ? new ShadowReceiverMasks() : null;
		receiverMasks?.Begin( system.Device );
		keptCascades = 0;
		mapper.InFlight = true;
		reportNotes.Clear();

		var view = main.View;
		mapper.View = InfoOf( view, skybox );
		mapper.View.ReadsShadowsOffSurfaces = readsShadowsOffSurfaces || receiverMasks is { EffectsReadSunShadows: true };
		mapper.View.CullingBoxesRevision = world.CullingBoxesRevision;
		mapper.View.CasterBounds = enabled && !skybox && world.Lighting.SunEnabled && world.Lighting.SunShadows ? CasterBounds( world ) : null;

		// A view drawn before its frame's lead draws the sun's cascades for the lead, which then takes them
		var lead = skybox ? null : view.CascadesFor;
		mapper.HasLead = LeadCascades && lead is not null && lead != view && !lead.Reflection && !lead.Orthographic;
		mapper.Lead = mapper.HasLead ? InfoOf( lead, false ) : default;
		if ( mapper.HasLead )
		{
			mapper.Lead.Root = lead;
			mapper.Lead.CullingBoxesRevision = world.CullingBoxesRevision;
			mapper.Lead.CasterBounds = mapper.View.CasterBounds;
		}
		mapper.InitForView();

		PrepareSun( world.Lighting, enabled || skybox );
		if ( enabled ) PrepareLocalLights( lightBinner );
		if ( enabled ) PrepareExtraSuns( world.Lighting, lightBinner );

		foreach ( var (key, pass) in passPool )
		{
			if ( !key.Map.IsDisposed ) continue;
			system.Device.ReleaseView( pass );
			passPool.Remove( key );
		}

		foreach ( var map in copiedCaches.Keys )
		{
			if ( map.IsDisposed ) copiedCaches.Remove( map );
		}
	}

	/// <summary>
	/// Whether a view drawn before its frame's lead (<see cref="RenderView.CascadesFor"/>) draws the sun's cascades for it (on
	/// unless <c>-no-lead-cascades</c>). Off, each fits and draws its own.
	/// </summary>
	internal static bool LeadCascades { get; set; } = !Array.Exists( Environment.GetCommandLineArgs(), a => a.Equals( "-no-lead-cascades", StringComparison.OrdinalIgnoreCase ) );

	/// <summary>
	/// The shadow mapper's picture of <paramref name="view"/>: what its cascades are fit to and depend on.
	/// </summary>
	internal static ShadowViewInfo InfoOf( RenderView view, bool skybox ) => new()
	{
		// Cascades fit the view from its near plane, which an oblique projection leans along its clip plane
		ProjectionToView = view.SquareViewToProjection.Inverted,
		ReceiverProjection = view.UnjitteredViewToProjection,
		ViewToWorldRotation = view.WorldToViewRotation.Transpose(),
		CameraPosition = view.Position,
		Camera = view,
		ViewportSize = new Vector2( view.Viewport.Width, view.Viewport.Height ),
		RenderTags = view.RenderTags,
		ExcludeTags = view.ExcludeTags,
		SubWorlds = view.SubWorlds,
		IsSkybox = skybox,
		IsReflection = view.Reflection,
		NoShadows = view.Reflection && !view.ReflectionShadows,
		RootState = (view.FieldOfView, view.Viewport.Width, view.TextureLodScale, view.FallbackTextureLodScale, view.Capture, view.HostView),
	};

	/// <summary>
	/// The frame was never submitted: forget that its shadow maps were drawn, so they're drawn again.
	/// </summary>
	public void Abandon()
	{
		mapper.Abandon();

		// What it gave the lights was never drawn: the inspector keeps the last submitted reports
		reportNotes.Clear();

		// Nor were the cache's tiles made
		cacheTilesOf = null;

		// Nor did its cascade views or tiles, or its local maps' copies
		Array.Clear( cascadeContents );
		copiedCaches.Clear();
	}

	/// <summary>
	/// The frame was submitted: its shadow maps are drawn, for the views after it.
	/// </summary>
	public void Submitted() => mapper.InFlight = false;

	/// <summary>
	/// The whole frame was submitted (not only its shadow maps, which a child view's may be before the frame records the rest,
	/// <see cref="Submitted"/>): what it gave each light is published for the inspector (<see cref="ShadowReportSlot"/>).
	/// </summary>
	public void PublishReports() => ShadowReportSlot.Publish( reportNotes );

	/// <summary>
	/// Start culling the selected views on the job dispatcher's workers, so the caller can prepare the main view
	/// meanwhile. Culling reads the world and writes only the shadow views. Join before <see cref="PreparePasses"/>.
	/// </summary>
	public JobHandle BeginCull()
	{
		if ( passes.Count == 0 ) return default;
		var typeFeatures = system.PrepareCullFeatures( world );

		if ( !system.ParallelRecording )
		{
			CullPasses( typeFeatures );
			return default;
		}

		return JobDispatcher.Begin( 1, (Shadows: this, TypeFeatures: typeFeatures), static ( state, _ ) =>
		{
			using var rendering = RenderHost.Rendering( state.Shadows.system.Host );
			state.Shadows.CullPasses( state.TypeFeatures );
		} );
	}

	/// <summary>
	/// Prepare the culled views, serially because transforms share one buffer.
	/// </summary>
	public void PreparePasses( TransformBuffer transforms )
	{
		foreach ( var pass in Passes )
			system.Prepare( world, pass, transforms );

		KeepUnchangedMaps();

		this.world = null;
		this.main = null;
	}

	/// <summary>
	/// Leave out the views that would leave their maps as they are: a cascade's that draw no casters, into a map that holds
	/// just the clear or the copy of an unchanged cache they'd start from (their tiles stay too, <see cref="MarkCascades"/>),
	/// and a local light's whose faces draw no casters over a copy of its cache the map already holds. Every other view is
	/// drawn, and its map's version moves on.
	/// </summary>
	void KeepUnchangedMaps()
	{
		drawn.Clear();
		keptCascades = 0;
		var cascades = mapper.Cascades;
		var all = Passes;
		for ( int start = 0, end; start < all.Length; start = end )
		{
			var pass = all[start];
			end = start + 1;

			// A local light's map over a copy of its cache: its faces' views run together, and are kept or drawn together
			if ( pass.LightSphere is not null && pass.CachedStatic is not null )
			{
				while ( end < all.Length && all[end].TargetMap == pass.TargetMap ) end++;
				KeepOrDraw( all[start..end] );
				continue;
			}

			var cascade = -1;
			for ( int i = 0; i < cascades.Length; i++ )
			{
				if ( cascades[i] == pass.TargetMap ) { cascade = i; break; }
			}

			if ( cascade >= 0 && Keeps( ref cascadeContents[cascade], pass ) )
			{
				keptCascades |= 1u << cascade;
				continue;
			}

			pass.TargetMap.MarkDrawn( pass.TargetSlice );
			if ( cascade >= 0 ) cascadeContents[cascade].MapVersion = pass.TargetMap.Version;
			drawn.Add( pass );
		}
	}

	/// <summary>
	/// Keep faces that already contain an unchanged cache without live casters. Restore or redraw only the others.
	/// Backends without individual face copies retain the whole-cube copy path.
	/// </summary>
	void KeepOrDraw( ReadOnlySpan<ViewPass> faces )
	{
		var map = faces[0].TargetMap;
		var source = faces[0].CachedStatic;
		var allBits = (1u << faces.Length) - 1;
		uint live = 0;
		for ( int i = 0; i < faces.Length; ++i )
			if ( DrawsOnTop( faces[i] ) ) live |= 1u << i;

		uint priorPlain = 0;
		if ( copiedCaches.TryGetValue( map, out var held ) && held.Source == source && held.Version == map.Version )
		{
			if ( held.SourceVersion == source.Version ) priorPlain = held.PlainFaces;
			else if ( map.IsCube )
			{
				var before = held.SourceFaces;
				for ( int i = 0; i < faces.Length; ++i )
					if ( before[i] == source.Faces[i] ) priorPlain |= held.PlainFaces & (1u << i);
			}
		}

		var dirty = allBits & (~priorPlain | live);
		bool partial = map.IsCube && dirty != allBits && system.Device.SupportsShadowCubeFaceCopies;
		for ( int i = 0; i < faces.Length; ++i )
		{
			uint bit = 1u << i;
			bool draws = partial ? (dirty & bit) != 0 : dirty != 0 && (i == 0 || (live & bit) != 0);
			if ( !draws )
			{
				mapper.Refund( map, 1 );
				continue;
			}

			var face = faces[i];
			face.CopyStaticCubeFace = partial;
			map.MarkDrawn( face.TargetSlice );
			drawn.Add( face );
		}

		copiedCaches[map] = new CopiedCache( source, source.Version, source.Faces, map.Version, allBits & ~live,
			world.LocalCasterChanges, world.LocalCasterChanges.Revision, world.Structure, system.Host.Shadows.AnimatedCasters, SizeCull.LocalTexels );
	}

	/// <summary>
	/// Whether a view draws casters: its own, or its resident list's, which its culling left out.
	/// </summary>
	bool DrawsOnTop( ViewPass pass ) => HasCasters( pass ) || system.DrawsResident( pass );

	/// <summary>
	/// Whether the cascade's map already holds what <paramref name="pass"/> would leave in it; if not, it's what the view will.
	/// </summary>
	bool Keeps( ref CascadeContents held, ViewPass pass )
	{
		var map = pass.TargetMap;
		var source = pass.CachedStatic;

		// A whole clear or copy with nothing drawn on top. Resident lists draw what the visible lists don't show
		var plain = !pass.ClearShadowRegion && pass.TargetSlice == 0 && !HasCasters( pass ) && !system.DrawsResident( pass );
		if ( plain && held.Map == map && held.MapVersion == map.Version && held.Plain && held.Source == source
			&& (source is null || (held.SourceVersion == source.Version && held.Offset == pass.CacheOffset)) )
			return true;

		if ( held.Map != map ) held = new CascadeContents { Map = map };
		held.Plain = plain;
		held.Source = source;
		held.SourceVersion = source?.Version ?? 0;
		held.Offset = pass.CacheOffset;
		return false;
	}

	/// <summary>
	/// Prepare sun lighting; skybox foliage still needs <c>g_DirectionalLightEnabled</c> without cascades.
	/// </summary>
	void PrepareSun( SceneLighting lighting, bool enabled )
	{
		if ( !lighting.SunEnabled )
		{
			if ( enabled && Reports ) Note( lighting.SunShadowReport, 0, 0, ShadowDenial.NoLight );
			return;
		}

		var color = lighting.SunColor;
		var sun = new ShadowLight
		{
			Key = lighting,
			Type = ShadowLightType.Directional,
			Direction = lighting.SunDirection,
			Color = new Vector3( color.r, color.g, color.b ),
			FogStrength = lighting.SunFogStrength,
			Hardness = lighting.SunShadowHardness,
			Bias = lighting.SunShadowBias,
			ShadowsEnabled = enabled && lighting.SunShadows,
			Cascades = lighting.SunShadowCascades,
			CascadeSplitRatio = lighting.SunShadowSplitRatio,

			// Baked suns leave static casters to the lightmaps
			Baked = lighting.SunShadowsBaked,

			// What the cached far cascade holds changed
			StaticChanges = world.StaticChanges,
			SettledChanges = world.SettledChanges,
		};

		mapper.DoDirectionalLight( sun );

		if ( !enabled || !Reports ) return;
		var cascades = mapper.Cascades;
		var denied = !lighting.SunShadows ? ShadowDenial.Off : !mapper.Limits.CascadesEnabled ? ShadowDenial.QualityOff : ShadowDenial.None;
		Note( lighting.SunShadowReport, cascades.Length > 0 ? cascades[0].Resolution : 0, cascades.Length, denied );
	}

	/// <summary>
	/// Whether this view says what each light's shadow came to (<see cref="ShadowReport"/>): not a reflection's or a skybox's,
	/// which draw fewer or none.
	/// </summary>
	bool Reports => !mapper.View.NoShadows && !mapper.View.IsReflection && !mapper.View.IsSkybox;

	// What this view gave each light, published once its frame is submitted (ShadowReportSlot)
	readonly List<(ShadowReportSlot Slot, ShadowReport Report)> reportNotes = new();

	void Note( ShadowReportSlot slot, int resolution, int maps, ShadowDenial denied )
	{
		var report = new ShadowReport();
		report.Note( mapper.Host.FrameCount, resolution, maps, denied );
		reportNotes.Add( (slot, report) );
	}

	/// <summary>
	/// Give the extra suns that cast shadows their maps, after the local lights' (<see cref="LightBinnerFeature.ExtraSunCount"/>).
	/// </summary>
	void PrepareExtraSuns( SceneLighting lighting, LightBinnerFeature lightBinner )
	{
		var suns = CollectionsMarshal.AsSpan( lighting.ExtraSuns );

		// Black ones light nothing, so the binner leaves them out: say so
		for ( int i = 0; i < suns.Length && i < SceneLighting.MaxExtraSuns && Reports; i++ )
		{
			if ( suns[i].Color is { r: <= 0, g: <= 0, b: <= 0 } ) Note( lighting.ExtraSunShadowReports[i], 0, 0, ShadowDenial.NoLight );
		}
		for ( int i = 0; i < lightBinner.ExtraSunCount; i++ )
		{
			var source = lightBinner.ExtraSunSource( i );
			ref readonly var sun = ref suns[source];
			var reported = Reports && source < SceneLighting.MaxExtraSuns;
			if ( !sun.Shadows )
			{
				if ( reported ) Note( lighting.ExtraSunShadowReports[source], 0, 0, ShadowDenial.Off );
				continue;
			}

			var light = new ShadowLight
			{
				Key = lighting,
				Type = ShadowLightType.Directional,
				Direction = sun.Direction,
				Hardness = sun.ShadowHardness,
				Bias = sun.ShadowBias,
				ShadowsEnabled = true,
				Baked = sun.ShadowsBaked,
			};

			lightBinner.SetExtraSunShadow( i, mapper.FindOrCreateExtraSunShadow( i, light ) );
			if ( reported ) Note( lighting.ExtraSunShadowReports[source], mapper.Granted, 1, mapper.Denied );
		}
	}

	/// <summary>
	/// Allocate local shadows in priority order until the budget runs out.
	/// </summary>
	void PrepareLocalLights( LightBinnerFeature lightBinner )
	{
		var lights = lightBinner.PackedLights;
		var view = main.View;
		mapper.ForCapture = view.Capture;
		bool checkExclusions = view.ExcludeTags.Length > 0 && !mapper.View.NoShadows && mapper.LocalShadowsEnabled;
		for ( int i = 0; i < lights.Length; i++ )
		{
			var light = lights[i];
			if ( !light.RendersShadowMap )
			{
				if ( Reports ) Note( light.ShadowReport, 0, 0, light.CastShadows ? ShadowDenial.Baked : ShadowDenial.Off );
				continue;
			}

			if ( checkExclusions )
			{
				mapper.View.IgnoreLocalExcludeTags = !system.HasExcludedShadowCaster( world, view );
				checkExclusions = false;
			}

			var transform = light.Transform;
			var shadowLight = new ShadowLight
			{
				Key = light,
				Type = light.Kind == LightObject.LightKind.Spot ? ShadowLightType.Spot : ShadowLightType.Point,
				Position = transform.Position,
				Rotation = transform.Rotation,
				TransformVersion = light.TransformVersion,
				Radius = light.Radius,
				ConeOuter = light.ConeOuter,
				Hardness = light.ShadowHardness,
				Bias = light.ShadowBias,
				Static = light.IsStatic,

				// A mixed light's static shadows are in its lightmaps, so its maps leave static casters out
				Baked = light.Baked,
				StaticChanges = world.StaticChanges,
				SettledChanges = world.SettledChanges,
			};

			lightBinner.SetShadowMapIndex( i, mapper.FindOrCreateShadowMaps( shadowLight, lightBinner.ScreenSize( i ) ) );
			if ( Reports ) Note( light.ShadowReport, mapper.Granted, shadowLight.Type == ShadowLightType.Point ? 6 : 1, mapper.Denied );
		}

		// Lights past what the view packs aren't lit, so cast nothing either
		if ( Reports )
		{
			foreach ( var light in lightBinner.Unpacked ) Note( light.ShadowReport, 0, 0, ShadowDenial.TooManyLights );
		}
	}

	/// <summary>
	/// Queue a requested shadow pass for later culling.
	/// </summary>
	public System.Numerics.Matrix4x4 RenderShadowView( in ShadowViewDesc desc )
	{
		if ( !passPool.TryGetValue( (desc.Target, desc.Slice, desc.Region), out var pass ) )
			passPool[(desc.Target, desc.Slice, desc.Region)] = pass = new ViewPass { View = new RenderView() };

		var viewport = desc.Viewport.Width > 0 ? desc.Viewport : new Rect( 0, 0, desc.Resolution, desc.Resolution );

		passes.Add( pass );
		pass.Reset( featureCount );
		pass.IsShadow = true;
		pass.Root = desc.Root as RenderView ?? main.View;
		pass.TargetMap = desc.Target;
		pass.TargetSlice = desc.Slice;
		pass.CachedStatic = desc.CachedStatic;
		pass.DepthBias = desc.DepthBias;
		pass.SlopeScaledDepthBias = desc.SlopeScaledDepthBias;
		pass.StaticFilter = desc.StaticFilter;
		pass.TexelSized = desc.Orthographic && desc.TexelSized;
		var lodScale = desc.CacheTexelLods ? 1.0f : pass.Root.LodScale;
		pass.LodTexelsPerUnit = desc.Orthographic && desc.TexelLods ? viewport.Width * lodScale / MathF.Max( desc.Width, 1 ) : 0;
		pass.SplitsLods = desc.SplitsLods && pass.LodTexelsPerUnit > 0;
		pass.SettledStamp = desc.SettledStamp;
		pass.RestlessStamp = desc.RestlessStamp;
		pass.NewlySettled = desc.NewlySettled;
		pass.CacheOffset = desc.CacheOffset;
		pass.ClearShadowRegion = desc.Region != 0;
		pass.HasReceivers = desc.HasReceivers;
		pass.Receivers = desc.Receivers;
		pass.ReceiverMasks = null;
		pass.ReceiverMaskAt = -1;

		var view = pass.View;
		view.Name = desc.Name;
		view.Position = desc.Position;
		view.Rotation = desc.Rotation;
		view.Orthographic = desc.Orthographic;
		view.OrthoSize = new Vector2( desc.Width, desc.Height );
		view.FieldOfView = desc.FieldOfView;
		view.ZNear = desc.ZNear;
		view.ZFar = desc.ZFar;
		view.Viewport = viewport;
		view.Update();

		// A sun's view culls only where its shadows can reach the receivers reading it, across the light
		float x0 = -1, x1 = 1, y0 = -1, y1 = 1;
		if ( desc.HasReceivers && desc.Orthographic && desc.Receivers.ClipRect( view.WorldToProjection, desc.Width, out x0, out x1, out y0, out y1 ) )
			view.CullWithin( x0, x1, y0, y1 );

		// And, on the GPU, only where the main view's depth and the receivers it doesn't hold read it (ShadowReceiverMasks)
		if ( desc.HasReceivers && desc.Orthographic && ShadowReceiverMasks.Enabled && system.DepthPrepass && main?.View is { Reflection: false, Capture: false, Orthographic: false } )
		{
			receiverMasks ??= new ShadowReceiverMasks();
			var at = receiverMasks.Add( view.WorldToProjection, desc.Receivers );
			if ( at >= 0 )
			{
				pass.ReceiverMasks = receiverMasks.Buffer;
				pass.ReceiverMaskAt = at;
			}
		}

		// Local-light views share a sphere query during CullPasses.
		pass.LightSphere = desc.Orthographic ? null : (desc.Position, desc.ZFar);
		return view.WorldToProjection;
	}

	/// <summary>
	/// Group views sharing a light-sphere query, then cull balanced chunks.
	/// Workers read the world and write only per-view lists; cascades use separate groups.
	/// </summary>
	void CullPasses( int[] typeFeatures )
	{
		using var rendererAllocations = Borealis.RendererAllocations.Measure();
		var count = passes.Count;
		if ( count == 0 ) return;

		groupStarts.Clear();
		for ( int i = 0; i < count; i++ )
		{
			if ( i == 0 || !SharesQuery( passes[i - 1], passes[i] ) ) groupStarts.Add( i );
		}
		groupStarts.Add( count );

		// Balance view counts without splitting query groups.
		var parallel = system.ParallelRecording && (count >= MinParallelCullViews || world.Count >= MinParallelCullObjects);
		var chunks = parallel ? Math.Min( groupStarts.Count - 1, MaxCullJobs ) : 1;
		var share = (count + chunks - 1) / chunks;
		chunkStarts.Clear();
		chunkStarts.Add( 0 );
		for ( int g = 1; g < groupStarts.Count - 1; g++ )
		{
			if ( groupStarts[g] - groupStarts[chunkStarts[^1]] >= share ) chunkStarts.Add( g );
		}
		chunkStarts.Add( groupStarts.Count - 1 );

		var chunkCount = chunkStarts.Count - 1;
		if ( chunkCandidates.Length < chunkCount )
		{
			var old = chunkCandidates.Length;
			Array.Resize( ref chunkCandidates, chunkCount );
			for ( int i = old; i < chunkCount; i++ ) chunkCandidates[i] = new List<int>();
		}

		if ( chunkCount == 1 )
		{
			CullChunk( 0, typeFeatures );
			return;
		}

		// Workers and the caller share chunk claiming.
		JobDispatcher.For( chunkCount, (Shadows: this, TypeFeatures: typeFeatures), static ( state, chunk ) =>
		{
			using var rendering = RenderHost.Rendering( state.Shadows.system.Host );
			state.Shadows.CullChunk( chunk, state.TypeFeatures );
		}, itemsPerBatch: 1 );
	}

	/// <summary>Whether cached shadow overlays skip subtrees entirely held by their static maps.</summary>
	internal static bool MarksUnsettled { get; set; } = true;

	/// <summary>
	/// Whether views share a map and light sphere. Frustum queries are never shared.
	/// </summary>
	static bool SharesQuery( ViewPass a, ViewPass b )
		=> a.LightSphere is { } sphere && sphere == b.LightSphere && a.TargetMap == b.TargetMap
			&& a.StaticFilter == b.StaticFilter && a.TreeKept == b.TreeKept
			&& a.SettledStamp == b.SettledStamp && a.RestlessStamp == b.RestlessStamp;

	/// <summary>
	/// Whether views sharing a light-sphere query are culled together (<see cref="RenderSystem.CullGroup"/>). Off: each on its own.
	/// </summary>
	internal static bool GroupCulls { get; set; } = true;

	/// <summary>
	/// Cull the groups in chunk <paramref name="chunk"/>, with that chunk's own candidate list.
	/// </summary>
	void CullChunk( int chunk, int[] typeFeatures )
	{
		using var zone = Zones.ShadowCull.Start();
		var candidates = chunkCandidates[chunk];
		for ( int g = chunkStarts[chunk]; g < chunkStarts[chunk + 1]; g++ )
		{
			var first = groupStarts[g];
			var end = groupStarts[g + 1];
			var inFrustum = RenderSystem.FindCandidates( world, passes[first], candidates, out var inTree, out _ );

			// A cube's faces test each candidate's filters once, then their frustums
			if ( end - first > 1 && GroupCulls && system.CullGroup( world, passes, first, end, candidates, inTree, typeFeatures ) ) continue;

			for ( int i = first; i < end; i++ )
				system.CullShadow( world, passes[i], candidates, inTree, inFrustum, typeFeatures );
		}
	}

	/// <summary>
	/// Reuse one persistent target per cascade: the shared set's (<see cref="Shared"/>) when this system may draw into it.
	/// </summary>
	public ShadowMap GetCascadeTarget( int cascade, int resolution ) => SharedNow() is { } shared
		? KeepTarget( ref shared.Cascades[cascade], resolution, system.Host.FrameCount )
		: KeepTarget( ref cascadeTargets[cascade], resolution, setups );

	/// <summary>
	/// Reuse one persistent target per extra sun: the shared set's (<see cref="Shared"/>) when this system may draw into it.
	/// </summary>
	public ShadowMap GetExtraSunTarget( int sun, int resolution ) => SharedNow() is { } shared
		? KeepTarget( ref shared.ExtraSuns[sun], resolution, system.Host.FrameCount )
		: KeepTarget( ref extraSunTargets[sun], resolution, setups );

	/// <summary>Account for this whole set before choosing any directional projection.</summary>
	public int BudgetSunResolution( int first, int count, int resolution, bool extraSun = false )
	{
		var shared = SharedNow();
		var targets = extraSun ? shared?.ExtraSuns ?? extraSunTargets : shared?.Cascades ?? cascadeTargets;
		var targetBytes = ShadowMap.BytesFor( 1, false, TextureFormat.D32 );
		for ( ; resolution >= 32; resolution = resolution / 2 / 32 * 32 )
		{
			var replacements = 0;
			for ( int i = first; i < first + count; ++i )
				if ( targets[i]?.Resolution != resolution ) ++replacements;
			if ( mapper.Cache.TryFitBytes( replacements * targetBytes * resolution * resolution ) ) return resolution;
		}
		return 0;
	}

	/// <summary>
	/// Sun cascade and extra sun targets this system draws into in turn with others (a cube capture's six faces, each a system of
	/// its own, render one after another and read their cascades only in their own frame), rather than a set of its own each:
	/// six sets of driver allocations and their memory. Null for its own.
	/// </summary>
	internal SharedShadowTargets Shared { get; set; }

	/// <summary>
	/// The bytes of its device's shadow map textures (<see cref="RenderStats.ShadowResidentBytes"/>, <see cref="ShadowCache.ResidentBytes"/>):
	/// every renderer's local maps, caches, pool, far caches, cascade and extra sun targets on it.
	/// </summary>
	internal long ResidentBytes => mapper.Cache.ResidentBytes;


	/// <summary>
	/// The shared targets, unless another system's shadows drawn into them aren't submitted yet: then this frame draws into its own.
	/// </summary>
	SharedShadowTargets SharedNow()
	{
		if ( Shared is not { } shared ) return null;
		if ( shared.User is { } user && user != this && user.mapper.InFlight ) return null;
		shared.User = this;
		return shared;
	}

	ShadowMap KeepTarget( ref ShadowMap target, int resolution, ulong frame )
	{
		if ( target is null || target.Resolution != resolution )
		{
			target?.Dispose();
			target = new ShadowMap( system.Device, resolution, false, TextureFormat.D32 );
		}

		target.UsedFrame = frame;
		return target;
	}

	/// <summary>
	/// Frames a sun's cascade or extra sun target stays made with no sun drawing into it; then it's freed, and made again when
	/// one next does. A camera whose map was unloaded kept its four 2048x2048 cascades (64 MiB) while it lived. A system's own
	/// targets count its own frames, so one drawn now and then (a capture's) keeps them; a shared set's count the host's.
	/// </summary>
	internal const ulong IdleTargetFrames = 600;

	/// <summary>Sun targets freed after no sun drew into them for <see cref="IdleTargetFrames"/>, for tests.</summary>
	internal int TargetsIdled { get; private set; }

	// This system's frames (Setup): what its own targets are stamped with while it prepares
	ulong setups;

	// Before the frame's maps are made: this frame's suns asked for theirs while preparing, so an idle one isn't this frame's
	void FreeIdleTargets()
	{
		FreeIdle( cascadeTargets, setups );
		FreeIdle( extraSunTargets, setups );
		setups++;
		if ( Shared is { } shared )
		{
			FreeIdle( shared.Cascades, system.Host.FrameCount );
			FreeIdle( shared.ExtraSuns, system.Host.FrameCount );
		}
	}

	void FreeIdle( ShadowMap[] targets, ulong frame )
	{
		for ( int i = 0; i < targets.Length; i++ )
		{
			if ( targets[i] is not { } target || frame - target.UsedFrame < IdleTargetFrames ) continue;
			target.Dispose();
			targets[i] = null;
			TargetsIdled++;
		}
	}

	/// <summary>
	/// Resolve shadow textures/indices and upload lighting buffers before render passes.
	/// </summary>
	public void Setup( GpuContext context, GpuTexture contactShadowMask = null )
	{
		FreeIdleTargets();
		mapper.ResolveTextureIndices();

		// Assign the contact mask after CPU-only Prepare fills sun constants.
		if ( contactShadowMask is not null && mapper.DirectionalLightData.Enabled )
			mapper.DirectionalLightData.ShadowMaskTextureIndex = (uint)contactShadowMask.BindlessIndex;

		targets.Clear();
		foreach ( var pass in Drawn )
		{
			pass.Target = pass.TargetMap.Texture;
			if ( targets.Count == 0 || targets[^1] != pass.TargetMap )
				targets.Add( pass.TargetMap );
		}

		MarkCascades();
		PlanCacheTiles();

		var attributes = context.Attributes;
		attributes.Set( ProjectedShadowsName, projectedRing.Upload( context, mapper.ProjectedShadowData ) );
		attributes.Set( ProjectedCubeShadowsName, cubeRing.Upload( context, mapper.ProjectedCubeShadowData ) );
		attributes.Set( ShadowFilterQualityName, mapper.ShadowFilter );
	}

	//
	// Cheaper sun shadow sampling: a lit shader skips the filter where a cascade drew nothing, and, with ShadowMapper.CascadeTiles
	// on, where the receiver is nearer the sun than every caster the filter could reach, or behind all of them
	//

	/// <summary>
	/// Texels along each side of a tile.
	/// </summary>
	const int TileTexels = 32;

	static readonly StringToken ShadowTilesName = new( "ShadowTiles" );
	static readonly StringToken ShadowTileDepthName = new( "ShadowTileDepth" );
	static readonly StringToken ShadowTilesInName = new( "ShadowTilesIn" );
	static readonly StringToken ShadowTilesOutName = new( "ShadowTilesOut" );
	static readonly StringToken WidenCombo = new( "D_WIDEN" );

	static GpuMaterial TilesCompute => RenderHost.Current.Device.PassMaterial( GpuPassMaterial.ShadowTiles );

	/// <summary>
	/// Make the tiles' shader on the main thread: made where it's first dispatched, on a recording thread, it isn't there
	/// for that frame, whose tiles would then say every receiver is lit.
	/// </summary>
	public static void WarmUp()
	{
		_ = TilesCompute;
		_ = CacheCopy;
	}

	// Each cascade's tiles side by side: their own min and max depth, then widened over their neighbours
	GpuTexture tilesRaw, tiles;

	// The cascades whose tiles are made this frame, a bit each
	uint tileCascades;

	/// <summary>
	/// Flag the cascades that drew nothing, and, with <see cref="ShadowMapper.CascadeTiles"/> on and any drawn, have their tiles
	/// made after the shadow passes (<see cref="BuildTiles"/>). After culling: a cascade with no caster left is empty, unless it starts from a cache.
	/// </summary>
	void MarkCascades()
	{
		tileCascades = 0;
		ref var sun = ref mapper.DirectionalLightData;
		var cascades = mapper.Cascades;
		if ( cascades.Length == 0 ) return;

		uint drawn = 0, empty = 0;
		for ( int i = 0; i < cascades.Length; i++ )
		{
			// A kept cascade is as its view last left it: empty when that only cleared it
			if ( (keptCascades & (1u << i)) != 0 )
			{
				drawn |= 1u << i;
				if ( cascadeContents[i].Source is null ) empty |= 1u << i;
				continue;
			}

			foreach ( var pass in Drawn )
			{
				if ( pass.TargetMap != cascades[i] ) continue;
				drawn |= 1u << i;
				if ( pass.CachedStatic is null && !HasCasters( pass ) ) empty |= 1u << i;
			}
		}

		// Cascades another view drew this frame keep the flags and tiles it made
		if ( drawn == 0 ) return;

		if ( !ShadowMapper.CascadeTiles )
		{
			sun.SetCascadeFlags( empty, 0 );
			mapper.PublishCascadeFlags();
			return;
		}

		var resolution = cascades[0].Resolution;
		var side = Math.Max( resolution / TileTexels, 1 );
		if ( tiles is null || tiles.Height != side )
		{
			tilesRaw?.Dispose();
			tiles?.Dispose();
			var desc = TextureDesc.Target( side * MaxCascades, side, TextureFormat.RG3232F ) with { Storage = true };
			tilesRaw = system.Device.CreateTexture( desc, "Borealis cascade tiles (raw)" );
			tiles = system.Device.CreateTexture( desc, "Borealis cascade tiles" );
			for ( int i = 0; i < cascadeContents.Length; i++ ) cascadeContents[i].TilesVersion = 0;
		}

		// Tiles are made again only for a map that changed since they were
		var lit = drawn & ~empty;
		for ( int i = 0; i < cascades.Length; i++ )
		{
			ref var held = ref cascadeContents[i];
			if ( (lit & (1u << i)) == 0 || (held.Map == cascades[i] && held.TilesVersion == cascades[i].Version) ) continue;
			tileCascades |= 1u << i;
			if ( held.Map == cascades[i] ) held.TilesVersion = cascades[i].Version;
		}

		if ( tileCascades != 0 ) WarmUp();
		sun.SetCascadeFlags( empty, lit != 0 ? tiles.BindlessIndex : 0 );
		mapper.PublishCascadeFlags();
	}

	static bool HasCasters( ViewPass pass )
	{
		// Casters its resident list draws, which its culling left out
		if ( pass.ResidentInView ) return true;

		foreach ( var list in pass.VisibleByFeature )
		{
			if ( list.Count > 0 ) return true;
		}

		return false;
	}

	/// <summary>
	/// Make the tiles of the cascades drawn this frame, once their shadow passes are done: the min and max depth of each 32x32
	/// texel tile, then each over its neighbours too, so one read covers the widest filter.
	/// </summary>
	void BuildTiles( GpuContext context, ReadOnlySpan<ShadowMap> cascades )
	{
		if ( tileCascades == 0 ) return;
		context.Invalidate();

		var side = tiles.Height;
		context.TextureBarrier( tilesRaw, GpuStage.ComputeShader, GpuAccess.ShaderRead, GpuStage.ComputeShader, GpuAccess.ShaderWrite, TextureLayout.General );

		using var lease = ParameterPool.Borrow( out var parameters );
		var material = TilesCompute;
		parameters.Set( ShadowTilesOutName, tilesRaw );
		parameters.SetCombo( WidenCombo, false );
		for ( int i = 0; i < cascades.Length; i++ )
		{
			if ( (tileCascades & (1u << i)) == 0 ) continue;
			DispatchRawTiles( context, material, parameters, cascades[i].Texture, i * side, side, side );
		}

		context.TextureBarrier( tilesRaw, GpuStage.ComputeShader, GpuAccess.ShaderWrite, GpuStage.ComputeShader, GpuAccess.ShaderRead, TextureLayout.ShaderRead );
		context.TextureBarrier( tiles, GpuStage.FragmentShader, GpuAccess.ShaderRead, GpuStage.ComputeShader, GpuAccess.ShaderWrite, TextureLayout.General );

		parameters.Recycle();
		parameters.Set( ShadowTilesInName, tilesRaw );
		parameters.Set( ShadowTilesOutName, tiles );
		parameters.SetCombo( WidenCombo, true );
		// Compact the active cascade indices so each dispatch slice widens one populated atlas column.
		uint columns = 0;
		int slices = 0;
		for ( uint pending = tileCascades; pending != 0; pending &= pending - 1 )
		{
			int i = System.Numerics.BitOperations.TrailingZeroCount( pending );
			columns |= (uint)i << (2 * slices++);
		}
		parameters.Set( ShadowTilesName, new Vector4( 0, side, columns, 0 ) );
		context.Dispatch( material, parameters, side, side, slices );

		context.TextureBarrier( tiles, GpuStage.ComputeShader, GpuAccess.ShaderWrite, GpuStage.FragmentShader | GpuStage.ComputeShader, GpuAccess.ShaderRead, TextureLayout.ShaderRead );
	}

	/// <summary>
	/// List this view's shadow maps for the shadow map debug view, laid out as thumbnails along the bottom of
	/// <paramref name="viewport"/>, a row of labels' room above each, rows stacking upwards while there's room. After
	/// <see cref="Setup"/>, which makes their textures.
	/// </summary>
	public void Describe( DebugViewReport report, Rect viewport )
	{
		var frame = system.Host.FrameCount;
		var size = MathF.Round( Math.Clamp( viewport.Height / 6, 96, 224 ) );
		var layout = new ThumbnailLayout( viewport, size );

		var cascades = mapper.Cascades;
		for ( int i = 0; i < cascades.Length; i++ )
			Add( report, ref layout, cascades[i], ShadowMapKind.Cascade, i, false, frame );

		// The far cascade's cache after them, framed as drawn this frame (green: a strip, changed cells or all of it) or kept
		// (grey); it's held wrapped around, so its picture is the cascade's cut into four and swapped
		if ( mapper.FarCacheMap is { } farCache ) Add( report, ref layout, farCache, ShadowMapKind.Cascade, cascades.Length, false, frame );

		var spots = mapper.SpotShadows;
		for ( int i = 0; i < spots.Count; i++ )
		{
			Add( report, ref layout, spots[i].ShadowMap, ShadowMapKind.Spot, i, false, spots[i].RenderedFrame );
			if ( spots[i].StaticCache is { } cache ) Add( report, ref layout, cache, ShadowMapKind.Spot, i, true, spots[i].StaticRenderedFrame );
		}

		var points = mapper.PointShadows;
		for ( int i = 0; i < points.Count; i++ )
		{
			Add( report, ref layout, points[i].ShadowMap, ShadowMapKind.Point, i, false, points[i].RenderedFrame );
			if ( points[i].StaticCache is { } cache ) Add( report, ref layout, cache, ShadowMapKind.Point, i, true, points[i].StaticRenderedFrame );
		}
	}

	void Add( DebugViewReport report, ref ThumbnailLayout layout, ShadowMap map, ShadowMapKind kind, int index, bool staticCache, ulong renderedFrame )
	{
		if ( map is not { HasTexture: true } || !layout.Place( kind == ShadowMapKind.Point ? 1.5f : 1, out var rect ) )
		{
			report.ShadowMapsNotShown++;
			return;
		}

		var rendered = false;
		foreach ( var pass in Drawn )
			rendered |= pass.TargetMap == map;

		report.ShadowMaps.Add( new ShadowMapInfo
		{
			Kind = kind,
			Index = index,
			StaticCache = staticCache,
			Resolution = map.Resolution,
			RenderedFrame = renderedFrame,
			Rendered = rendered,
			Thumbnail = rect,
			Texture = map.Texture,
		} );
	}

	/// <summary>
	/// Rows of thumbnails from the bottom left of a viewport, each thumbnail with room above it for its labels.
	/// </summary>
	struct ThumbnailLayout( Rect viewport, float size )
	{
		const float Margin = 8;
		const float LabelHeight = 46;

		float x = viewport.Left + Margin;
		float y = viewport.Bottom - Margin - size;

		/// <summary>
		/// Where the next thumbnail goes, <paramref name="aspect"/> times as wide as it's tall, or false when it's out of room.
		/// </summary>
		public bool Place( float aspect, out Rect rect )
		{
			var width = MathF.Round( size * aspect );
			if ( x + width > viewport.Right - Margin && x > viewport.Left + Margin )
			{
				x = viewport.Left + Margin;
				y -= size + LabelHeight + Margin;
			}

			rect = new Rect( x, y, width, size );
			if ( y - LabelHeight < viewport.Top || width > viewport.Width - Margin * 2 ) return false;

			x += width + Margin;
			return true;
		}
	}

	/// <summary>
	/// Make the shadow maps writable as depth, before any shadow view renders.
	/// </summary>
	public void BarrierToWrite( GpuContext context )
	{
		foreach ( var target in targets )
			context.BarrierToDepthWrite( target.Texture );
	}

	/// <summary>
	/// Make shadow maps readable and build tile ranges for the cascades that need them.
	/// </summary>
	public void ReadyForSampling( GpuContext context )
	{
		var cascades = mapper.Cascades;
		foreach ( var target in targets )
		{
			var pending = tileCascades;
			while ( pending != 0 )
			{
				int i = System.Numerics.BitOperations.TrailingZeroCount( pending );
				if ( target == cascades[i] ) break;
				pending &= pending - 1;
			}

			if ( pending == 0 ) context.BarrierToPixelShaderRead( target.Texture );
		}

		// A retained cascade may still need new tiles (e.g. after the tile atlas was rebuilt).
		for ( uint pending = tileCascades; pending != 0; pending &= pending - 1 )
		{
			int i = System.Numerics.BitOperations.TrailingZeroCount( pending );
			BarrierToTileRead( context, cascades[i].Texture );
		}

		BuildTiles( context, cascades );
	}

	/// <summary>
	/// Bind shadow targets/constants on the recording thread. The first share clears or copies the static cache.
	/// </summary>
	public void BeginPass( GpuContext context, ViewPass pass, bool clear )
	{
		var view = pass.View;
		var size = new Vector2( pass.Target.Width, pass.Target.Height );

		// Restore static depth before drawing live casters. The fast 2D path can draw or unwrap cached depth.
		var cached = pass.CachedStatic;
		if ( clear && cached is not null && (pass.CopyStaticCubeFace || pass.TargetSlice == 0) )
		{
			var scope = context.BeginGpuScope( "Shadow cache copy" );
			if ( pass.CopyStaticCubeFace )
				context.CopyShadowCubeFace( cached.Texture, pass.Target, pass.TargetSlice );
			else
				CopyStaticMap( context, pass, cached );
			context.EndGpuScope( scope );
		}

		context.Bind( new StageTarget
		{
			Context = context,
			Attributes = context.Attributes,
			Depth = pass.Target,
			DepthSlice = pass.TargetSlice,
			Size = new Vector2( pass.Target.Width, pass.Target.Height ),
			Viewport = view.Viewport,
			MaxZ = 1,
			ColorFormat = TextureFormat.None,
			Samples = 1,
		} );
		if ( clear && cached is null )
		{
			if ( pass.ClearShadowRegion )
			{
				var rect = view.Viewport;
				context.ClearDepthRegion( (int)rect.Left, (int)rect.Top, (int)rect.Right - (int)rect.Left, (int)rect.Bottom - (int)rect.Top );
			}
			else
			{
				context.Clear( Color.Black, clearColor: false );
			}
		}

		// The shadow view's own, which no key describes
		var constants = new ViewConstants();
		view.FillConstants( ref constants, size, system.Frame.Time );
		context.SetViewConstants( constants, null );
	}

	void CopyStaticMap( GpuContext context, ViewPass pass, ShadowMap cached )
	{
		var whole = !cached.IsCube && cached.Texture.Width == pass.Target.Width && cached.Texture.Height == pass.Target.Height;
		var tiles = whole && cacheTilesForCopy == cached ? cacheTiles : null;
		if ( tiles is not null && buildCacheTiles ) BuildCacheTiles( context, cached.Texture, tiles );
		if ( whole && DrawCache( context, cached.Texture, pass.Target, pass.CacheOffset, tiles ) ) return;
		if ( pass.CacheOffset == default ) context.CopyTexture( cached.Texture, pass.Target, cached.IsCube ? 6 : 1 );
		else CopyWrapped( context, cached.Texture, pass.Target, pass.CacheOffset );
	}

	static GpuMaterial CacheCopy => RenderHost.Current.Device.PassMaterial( GpuPassMaterial.ShadowCacheCopy );

	static readonly StringToken CacheDepthName = new( "ShadowCacheDepth" );
	static readonly StringToken CacheWrapName = new( "ShadowCacheWrap" );
	static readonly StringToken CacheTilesName = new( "ShadowCacheTiles" );
	static readonly StringToken CacheSparseName = new( "ShadowCacheSparse" );

	// The far cascade's cache is copied only where its 32x32 min/max tiles show a caster.
	GpuTexture cacheTiles;
	ShadowMap cacheTilesOf;
	ulong cacheTilesVersion;
	bool buildCacheTiles;
	ShadowMap cacheTilesForCopy;

	/// <summary>
	/// Whether this frame's far cascade copies its cache sparsely, and whether the cache's tiles are made again first: when it's
	/// a different cache or drawn since (its version moved on). After <see cref="KeepUnchangedMaps"/> has moved versions on.
	/// </summary>
	void PlanCacheTiles()
	{
		buildCacheTiles = false;
		cacheTilesForCopy = null;

		ShadowMap cache = null;
		foreach ( var pass in Drawn )
		{
			if ( pass.CachedStatic is { } c && c == mapper.FarCacheMap )
			{
				cache = c;
				break;
			}
		}

		// A frame that skips copying doesn't invalidate the tiles of an unchanged cache.
		if ( cache is null ) return;
		cacheTilesForCopy = cache;

		var side = Math.Max( cache.Resolution / TileTexels, 1 );
		if ( cacheTiles is null || cacheTiles.Width != side )
		{
			cacheTiles?.Dispose();
			cacheTiles = system.Device.CreateTexture( TextureDesc.Target( side, side, TextureFormat.RG3232F ) with { Storage = true }, "Borealis far cascade cache tiles" );
			cacheTilesOf = null;
		}

		if ( cacheTilesOf == cache && cacheTilesVersion == cache.Version ) return;
		cacheTilesOf = cache;
		cacheTilesVersion = cache.Version;
		buildCacheTiles = true;
		WarmUp();
	}

	/// <summary>
	/// The min and max depth of each 32x32 tile of the cache, as the cascades' raw tiles are made (<see cref="BuildTiles"/>).
	/// </summary>
	internal static void BuildCacheTiles( GpuContext context, GpuTexture cache, GpuTexture tiles )
	{
		context.Invalidate();
		BarrierToTileRead( context, cache );
		context.TextureBarrier( tiles, GpuStage.FragmentShader, GpuAccess.ShaderRead, GpuStage.ComputeShader, GpuAccess.ShaderWrite, TextureLayout.General );
		using var lease = ParameterPool.Borrow( out var parameters );
		parameters.Set( ShadowTilesOutName, tiles );
		parameters.SetCombo( WidenCombo, false );
		DispatchRawTiles( context, TilesCompute, parameters, cache, 0, tiles.Width, tiles.Height );
		context.TextureBarrier( tiles, GpuStage.ComputeShader, GpuAccess.ShaderWrite, GpuStage.FragmentShader, GpuAccess.ShaderRead, TextureLayout.ShaderRead );
	}

	static void BarrierToTileRead( GpuContext context, GpuTexture texture )
		=> context.TextureBarrier( texture, GpuStage.EarlyFragmentTests | GpuStage.LateFragmentTests, GpuAccess.DepthStencilAttachmentWrite,
			GpuStage.ComputeShader | GpuStage.FragmentShader, GpuAccess.ShaderRead, TextureLayout.ShaderRead );

	static void DispatchRawTiles( GpuContext context, GpuMaterial material, ShaderParameters parameters, GpuTexture depth, int x, int width, int height )
	{
		parameters.Set( ShadowTileDepthName, depth );
		parameters.Set( ShadowTilesName, new Vector4( x, width, 0, 0 ) );
		context.Dispatch( material, parameters, width * 8, height * 4, 1 );
	}

	static readonly StringToken DefaultMode = new( "Default" );

	/// <summary>
	/// Write a 2D cache's depth into a map the same size, unwrapped by <paramref name="offset"/> texels as <see cref="CopyWrapped"/>
	/// does: a full-screen draw that writes every texel's depth as the cache holds it, so the map stays a depth target.
	/// False when it couldn't draw yet (its pipeline is still being made): the caller copies instead.
	/// </summary>
	internal static bool DrawCache( GpuContext context, GpuTexture source, GpuTexture destination, Vector2Int offset, GpuTexture tiles = null )
	{
		int w = source.Width, h = source.Height;
		int ox = ((offset.x % w) + w) % w, oy = ((offset.y % h) + h) % h;
		context.BarrierToPixelShaderRead( source );
		context.Bind( new StageTarget
		{
			Context = context,
			Attributes = context.Attributes,
			Depth = destination,
			Size = new Vector2( w, h ),
			Viewport = new Rect( 0, 0, w, h ),
			MaxZ = 1,
			ColorFormat = TextureFormat.None,
			Samples = 1,
		} );

		// With the cache's tiles: the map cleared, and only the tiles that hold a caster written
		if ( tiles is not null ) context.Clear( Color.Black, clearColor: false );

		using var lease = ParameterPool.Borrow( out var parameters );
		parameters.Set( CacheDepthName, source );
		parameters.Set( CacheWrapName, new Vector4( ox, oy, w, h ) );
		if ( tiles is not null ) parameters.Set( CacheTilesName, tiles );

		// A quad a tile, those without a caster collapsed, where the wrap is a whole number of tiles; else every texel drawn,
		// those of tiles without a caster discarded
		var drew = false;
		if ( tiles is not null && ox % TileTexels == 0 && oy % TileTexels == 0 && w % TileTexels == 0 && h % TileTexels == 0 )
		{
			parameters.Set( CacheSparseName, 2.0f );
			drew = context.DrawFullscreenInstances( CacheCopy, parameters, DefaultMode, (w / TileTexels) * (h / TileTexels) );
		}

		if ( !drew )
		{
			parameters.Set( CacheSparseName, tiles is not null ? 1.0f : 0.0f );
			drew = context.DrawFullscreenNow( CacheCopy, parameters, DefaultMode );
		}

		return drew;
	}

	/// <summary>
	/// Copy a texture held wrapped around by <paramref name="offset"/> texels into one that isn't: four rectangles.
	/// </summary>
	static void CopyWrapped( GpuContext context, GpuTexture source, GpuTexture destination, Vector2Int offset )
	{
		int w = source.Width, h = source.Height;
		int ox = ((offset.x % w) + w) % w, oy = ((offset.y % h) + h) % h;
		context.CopyTextureRegion( source, destination, ox, oy, 0, 0, w - ox, h - oy );
		context.CopyTextureRegion( source, destination, 0, oy, w - ox, 0, ox, h - oy );
		context.CopyTextureRegion( source, destination, ox, 0, 0, h - oy, w - ox, oy );
		context.CopyTextureRegion( source, destination, 0, 0, w - ox, h - oy, ox, oy );
	}

	public void Dispose()
	{
		receiverMasks?.Dispose();
		receiverMasks = null;
		foreach ( var pass in passPool.Values ) system.Device.ReleaseView( pass );
		passPool.Clear();
		tilesRaw?.Dispose();
		tiles?.Dispose();
		tilesRaw = tiles = null;
		cacheTiles?.Dispose();
		cacheTiles = null;
		cacheTilesOf = null;
		projectedRing.Dispose();
		cubeRing.Dispose();

		for ( int i = 0; i < cascadeTargets.Length; i++ )
		{
			cascadeTargets[i]?.Dispose();
			cascadeTargets[i] = null;
		}

		for ( int i = 0; i < extraSunTargets.Length; i++ )
		{
			extraSunTargets[i]?.Dispose();
			extraSunTargets[i] = null;
		}

		// The shared maps only this system drew go now, and every one once no system is left to draw them
		mapper.Leave();
	}
}
