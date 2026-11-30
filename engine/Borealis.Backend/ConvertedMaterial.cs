using Borealis.Source2.Materials;
using Borealis.Source2.Shaders;
using Sandbox.ShaderCompiler;
using System.IO;
using System.Linq;
using System.Threading;

namespace Borealis.Backend;

/// <summary>
/// A <c>.vmat</c> material of a <c>.shader</c> that a surface stands in for (<see cref="SurfaceShaders.Convert"/>): the
/// surface's record filled from the material's values, field by field. A field takes the value of its <c>[Source]</c>
/// (a feature, a variable or <c>ShaderVersion</c>), else of its name with vfx's prefixes; textures load from the
/// material's texture of that name. Its render state is the surface's, changed by the material's values of the surface's
/// <c>[RenderState]</c> fields (<c>F_TRANSLUCENT</c> blending, <c>F_ALPHA_TEST</c> alpha-testing), as any material's.
/// </summary>
internal sealed class ConvertedMaterial : SurfaceMaterial
{
	static readonly string[] Prefixes = ["g_t", "g_fl", "g_f", "g_v", "g_n", "g_b", ""];

	ConvertedMaterial( string shader, Sandbox.ShaderCompiler.MaterialLayout layout ) : base( shader, layout.Size, Described( layout ).Hash, Described( layout ).States )
	{
		SetLayout( layout );
	}

	void SetLayout( Sandbox.ShaderCompiler.MaterialLayout layout )
	{
		this.layout = layout;

		// The words of fields its render state or pipelines' features read
		stateWords = new bool[(layout.Size + 3) / 4];
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( !field.IsFeature && field.RenderStates is not { Count: > 0 } ) continue;
			for ( int at = field.Offset / 4; at < (field.Offset + field.Size + 3) / 4 && at < stateWords.Length; at++ ) stateWords[at] = true;
		}
	}

	Sandbox.ShaderCompiler.MaterialLayout layout;
	bool[] stateWords;
	internal CompiledShader Schema { get; private set; }
	readonly Dictionary<string, object> overrides = new( StringComparer.OrdinalIgnoreCase );

	private protected override bool AffectsState( int offset ) => offset < 0 || offset / 4 >= stateWords.Length || stateWords[offset / 4];

	/// <summary>
	/// Set the fields a shader variable fills (<c>g_vColorTint</c>: a field whose <c>[Source]</c> it is, or named for it with
	/// vfx's prefixes), as code setting it on the material does. False when the surface has no such field.
	/// </summary>
	public bool Set( string variable, ReadOnlySpan<float> value )
	{
		if ( !SetFloatFields( variable, value ) ) return false;
		lock ( overrides )
		{
			if ( overrides.GetValueOrDefault( variable ) is float[] previous && previous.Length == value.Length )
			{
				if ( !System.Runtime.InteropServices.MemoryMarshal.AsBytes( value ).SequenceEqual( System.Runtime.InteropServices.MemoryMarshal.AsBytes( previous.AsSpan() ) ) )
					value.CopyTo( previous );
			}
			else overrides[variable] = value.ToArray();
		}
		return true;
	}

	bool SetFloatFields( string variable, ReadOnlySpan<float> value )
	{
		var found = false;
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( field.IsTexture || !Fills( field, variable ) ) continue;
			found = true;
			WriteField( field, value );
		}

		return found;
	}

	/// <summary>Set the texture fields a shader variable (<c>g_tColor</c>) fills, as <see cref="Set(string, ReadOnlySpan{float})"/> does values.</summary>
	public bool Set( string variable, GpuTexture texture )
	{
		var found = false;
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( !field.IsTexture || !Fills( field, variable ) || !Takes( field, texture ) ) continue;
			found = true;
			SetTexture( field.Offset, texture, field.Srgb );
		}

		if ( found )
			lock ( overrides ) overrides[variable] = texture;
		return found;
	}

	/// <summary>
	/// Set the fields a shader variable fills to an int code set (<c>Material.Set( string, int )</c>): an int or uint field
	/// exactly, a bool by non-zero, a float as the float of it. False when the surface has no such field.
	/// </summary>
	public bool Set( string variable, int value )
	{
		if ( !SetIntFields( variable, value ) ) return false;
		lock ( overrides )
			if ( overrides.GetValueOrDefault( variable ) is not int previous || previous != value ) overrides[variable] = value;
		return true;
	}

	bool SetIntFields( string variable, int value )
	{
		var found = false;
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( field.IsTexture || !Fills( field, variable ) ) continue;
			found = true;
			if ( field.Kind == MaterialFieldKind.Float ) SetFloat( field.Offset, value );
			else SetInt( field.Offset, field.Kind == MaterialFieldKind.Bool ? (value != 0 ? 1 : 0) : value );
		}

		return found;
	}

	/// <summary>
	/// Put back the texture of the fields a shader variable fills as the material has it without code's: its file's, else
	/// what an unset field takes (<see cref="FillUnsetTextures"/>). Code cleared the texture it set (<c>Material.Set( name, null )</c>).
	/// </summary>
	public void ResetTexture( string variable )
	{
		lock ( overrides ) overrides.Remove( variable );
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( !field.IsTexture || !Fills( field, variable ) ) continue;
			var own = File is { } file && Lookup( field, file.Textures, out _ ) is { } path && textureLoader?.Invoke( variable, path ) is { } loaded && Takes( field, loaded ) ? loaded : null;
			SetTexture( field.Offset, own ?? (field.Kind == MaterialFieldKind.Texture2D ? unsetFill : null), field.Srgb );
		}
	}

	/// <summary>The value of the first int, uint or bool field a shader variable fills, as the material draws with it; null when none does.</summary>
	internal int? IntValue( string variable )
	{
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( !field.IsTexture && field.Kind != MaterialFieldKind.Float && Fills( field, variable ) ) return GetInt( field.Offset );
		}

		return null;
	}

	/// <summary>What loads its file's textures, by variable and path (<see cref="Create(CompiledShader, MaterialFile, string, Func{string, string, GpuTexture})"/>), for <see cref="ResetTexture"/>.</summary>
	Func<string, string, GpuTexture> textureLoader;

	/// <summary>What its unset 2D texture fields took (<see cref="FillUnsetTextures"/>).</summary>
	GpuTexture unsetFill;

	/// <summary>The texture of the first texture field a shader variable (<c>g_tColor</c>) fills, or null.</summary>
	public GpuTexture Texture( string variable )
	{
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( field.IsTexture && Fills( field, variable ) ) return GetTexture( field.Offset );
		}

		return null;
	}

	/// <summary>The first component of the first float field a shader variable (<c>g_flRoughnessScaleFactor</c>) fills, as the material draws with it; null when none does.</summary>
	internal float? FloatValue( string variable )
	{
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( field.Kind == MaterialFieldKind.Float && Fills( field, variable ) ) return GetFloat( field.Offset );
		}

		return null;
	}

	/// <summary>The value of the field a feature (<c>F_ALPHA_TEST</c>) fills, as the material draws with it; null when the surface has none.</summary>
	internal int? FeatureValue( string feature )
	{
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( !field.IsTexture && field.Kind != MaterialFieldKind.Float && string.Equals( field.Source, feature, StringComparison.OrdinalIgnoreCase ) ) return GetInt( field.Offset );
		}

		return null;
	}

	/// <summary>
	/// Whether a texture field can hold <paramref name="texture"/>: a cube field only a cube (its view is the one the shader
	/// reads as a cube), a 2D field anything (a cube's 2D view, as native binds it). Null clears either.
	/// </summary>
	static bool Takes( MaterialField field, GpuTexture texture ) => field.Kind != MaterialFieldKind.TextureCube || texture is null || (texture.IsCube && !texture.IsArray);

	/// <summary>
	/// Every 2D texture field nothing has set takes <paramref name="texture"/>: a material made in code, as native makes one.
	/// A cube field left unset reads black (<c>MaterialTextureCube</c>).
	/// </summary>
	public void FillUnsetTextures( GpuTexture texture )
	{
		unsetFill = texture;
		for ( int f = 0; f < layout.Fields.Count; f++ )
		{
			var field = layout.Fields[f];
			if ( field.Kind == MaterialFieldKind.Texture2D && GetTexture( field.Offset ) is null ) SetTexture( field.Offset, texture, field.Srgb );
		}
	}

	IReadOnlyDictionary<string, int> featuresSet;

	/// <summary>The surface's feature rules for the material's shader (<see cref="RulesFor"/>), applied to its feature values.</summary>
	FeatureRules rules = FeatureRules.None;

	/// <summary>
	/// Feature values (<c>F_*</c>) set in code over the material's own, as <c>Material.SetFeature</c> does: every feature
	/// code set, so one no longer set goes back to the material's value (its file's, else off). The surface's feature rules
	/// apply to the two together, as native applies a shader's to them, so a feature code sets can turn off one of the
	/// file's (and back on once code stops setting it). The surface's fields whose <c>[Source]</c> is the feature take it;
	/// features it has no field for can still affect module attributes used by the scene.
	/// </summary>
	public void SetFeatures( IReadOnlyDictionary<string, int> features )
	{
		var previouslyDeclared = ModuleAttributes();
		var values = EffectiveFeatures( features );

		if ( featuresSet is not null )
		{
			foreach ( var (name, _) in featuresSet )
				if ( !values.ContainsKey( name ) ) SetIntFields( name, 0 );
		}

		foreach ( var (name, value) in values ) SetIntFields( name, value );

		featuresSet = features is { Count: > 0 } ? new Dictionary<string, int>( features, StringComparer.OrdinalIgnoreCase ) : null;

		// A field of its own or not (Create)
		var twoSided = Backfaces( values );
		if ( TwoSided != twoSided ) TwoSided = twoSided;

		var declared = DeclaredAttributes( Shader, values );
		Volatile.Write( ref moduleAttributes, declared );
		if ( !ReferenceEquals( previouslyDeclared, declared ) &&
			(previouslyDeclared.Count != declared.Count || previouslyDeclared.Any( item => !declared.TryGetValue( item.Key, out var value ) || value != item.Value )) ) Restamp();
	}

	Dictionary<string, int> EffectiveFeatures( IReadOnlyDictionary<string, int> overrides )
	{
		var values = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		if ( File?.Ints is { } file )
			foreach ( var (name, value) in file )
				if ( name.StartsWith( "F_", StringComparison.OrdinalIgnoreCase ) ) values[name] = value;
		if ( overrides is not null )
			foreach ( var (name, value) in overrides ) values[name] = value;
		rules.ApplyInPlace( values );
		return values;
	}

	/// <summary>
	/// A layout's hash and render state fields, made once per layout: every material of a compiled surface shares its layout,
	/// and each made them again (the hash from a string per field).
	/// </summary>
	static (uint Hash, SurfaceStateLayout States) Described( Sandbox.ShaderCompiler.MaterialLayout layout ) =>
		described.GetValue( layout, static l => new Tuple<uint, SurfaceStateLayout>( MaterialClassWriter.Hash( l ), l.States() ) ).ToValueTuple();

	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Sandbox.ShaderCompiler.MaterialLayout, Tuple<uint, SurfaceStateLayout>> described = new();

	Dictionary<string, bool> moduleAttributes;

	/// <summary>
	/// The bool attributes the surface's module declares (<c>BoolAttribute( overlay, true )</c>) for the material's feature
	/// values, as the material compiler reads them (<see cref="MaterialInputs.Attributes"/>), shared by materials with the
	/// same features.
	/// </summary>
	private protected override bool? ModuleAttribute( string name ) =>
		ModuleAttributes().TryGetValue( name, out var value ) ? value : null;

	Dictionary<string, bool> ModuleAttributes()
	{
		var declared = Volatile.Read( ref moduleAttributes );
		if ( declared is null ) Volatile.Write( ref moduleAttributes, declared = DeclaredAttributes( Shader, EffectiveFeatures( featuresSet ) ) );
		return declared;
	}

	static readonly Dictionary<string, (PassModule Module, Dictionary<string, bool> Attributes)> declaredAttributes = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// The <c>F_</c> names a module's text and every include it can follow name (<see cref="PassModule.BindingNames"/>), ignoring
	/// case: a feature value it doesn't name can't change what it reads, so materials that differ only in those share a read.
	/// </summary>
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PassModule, HashSet<string>> namedFeatures = new();

	static HashSet<string> NamedFeatures( PassModule module ) => namedFeatures.GetValue( module, static m =>
		new HashSet<string>( m.BindingNames().Where( n => n.StartsWith( "F_", StringComparison.OrdinalIgnoreCase ) ), StringComparer.OrdinalIgnoreCase ) );

	static Dictionary<string, bool> DeclaredAttributes( string path, IReadOnlyDictionary<string, int> ints )
	{
		var module = ModuleOf( path );
		var named = module is null ? null : NamedFeatures( module );
		var features = new SortedDictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (name, value) in ints ?? new Dictionary<string, int>() )
		{
			if ( name.StartsWith( "F_", StringComparison.OrdinalIgnoreCase ) && (named is null || named.Contains( name )) ) features[name] = value;
		}

		var key = path + "|" + string.Join( ",", features.Select( f => $"{f.Key}={f.Value}" ) );
		lock ( declaredAttributes )
		{
			if ( declaredAttributes.TryGetValue( key, out var known ) && ReferenceEquals( known.Module, module ) ) return known.Attributes;
		}

		var attributes = new Dictionary<string, bool>( StringComparer.OrdinalIgnoreCase );
		if ( module is not null )
		{
			foreach ( var (name, kind, value) in MaterialInputs.ReadAttributes( module, features ) )
			{
				if ( kind == "Bool" && value is [var first, ..] ) attributes.TryAdd( name, first != 0 );
			}
		}

		lock ( declaredAttributes ) declaredAttributes[key] = (module, attributes);
		return attributes;
	}

	static bool Fills( MaterialField field, string variable )
	{
		if ( field.Source is { } source ) return string.Equals( source, variable, StringComparison.OrdinalIgnoreCase );
		foreach ( var prefix in Prefixes )
		{
			if ( variable.Length == prefix.Length + field.Name.Length && variable.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) && variable.EndsWith( field.Name, StringComparison.OrdinalIgnoreCase ) ) return true;
		}

		return field.IsTexture && Numbered( field, variable );
	}

	/// <summary>
	/// Whether a texture variable is a numbered variant of a texture field's (<c>g_tColor2</c> for <c>Color</c>): the same
	/// texture made another way (vr_shared_standard_ps_code.fxc's, which vertex_color's materials name), as the material
	/// compiler's inputs take it (<see cref="MaterialInputs"/>).
	/// </summary>
	static bool Numbered( MaterialField field, string variable )
	{
		// g_t + the name, the first of its names
		var stem = Names( field )[0];
		if ( variable.Length <= stem.Length || !variable.StartsWith( stem, StringComparison.OrdinalIgnoreCase ) ) return false;
		for ( int i = stem.Length; i < variable.Length; i++ )
		{
			if ( !char.IsAsciiDigit( variable[i] ) ) return false;
		}

		return true;
	}

	/// <summary>The compiled material it was made from: the textures it names by shader variable, read or not.</summary>
	public MaterialFile File { get; private set; }

	/// <summary>
	/// One standing in for a shader alias's material the engine's flags miss, unless the material reads no baked light from a
	/// probe (<c>UsesBakedLightingFromProbe</c> off, as its <c>.shader</c> material or module has it): a surface's own
	/// <see cref="SurfaceMaterial.NeedsLightProbe"/> is always on.
	/// </summary>
	internal override bool NeedsUnflaggedLightProbe => BackendMaterial.ProbeAttributeFromAlias( File ) && Attribute( "UsesBakedLightingFromProbe", true );

	/// <summary>
	/// Whether the surface takes this material: every feature it reads (a field whose <c>[Source]</c> is an <c>F_</c>
	/// feature) is in the field's range. A surface declares the features it doesn't do as fields with <c>Range( 0, 0 )</c>,
	/// so materials that set them stay on their <c>.shader</c>. <paramref name="shader"/> is the material's <c>.shader</c>,
	/// when known: a translucency feature it doesn't read doesn't make the material blend.
	/// </summary>
	public static bool Accepts( CompiledShader compiled, MaterialFile file, ShaderFile shader = null )
	{
		var blends = false;
		foreach ( var field in compiled.Material.Fields )
		{
			if ( field.Source is not { } source || !source.StartsWith( "F_", StringComparison.Ordinal ) ) continue;
			var value = file.Value( source ) is { Length: > 0 } v ? v[0] : 0;
			if ( (field.Min is { } min && value < min) || (field.Max is { } max && value > max) ) return false;
			blends |= source is "F_TRANSLUCENT" or "F_ADDITIVE_BLEND";
		}

		// A translucent material converts only to a surface that reads its translucency features
		return blends || !Blended( file, shader );
	}

	/// <summary>
	/// Whether a material blends (<c>F_TRANSLUCENT</c> or <c>F_ADDITIVE_BLEND</c>), as BackendMaterial.IsTranslucent reads it:
	/// a feature counts only where its shader reads it (<see cref="ShaderFile.FeatureSelectsCode"/>), so a value another
	/// shader left in the material (blendable.shader's <c>F_ADDITIVE_BLEND</c>, which nothing in it reads) doesn't.
	/// </summary>
	static bool Blended( MaterialFile file, ShaderFile shader )
	{
		bool Set( string feature ) => file.Value( feature ) is [> 0, ..] && (shader is null || shader.FeatureSelectsCode( shader.FeatureIndex( feature ) ));
		return Set( "F_TRANSLUCENT" ) || Set( "F_ADDITIVE_BLEND" );
	}

	public static ConvertedMaterial Create( CompiledShader compiled, MaterialFile file, string name, Func<string, GpuTexture> loadTexture )
		=> Create( compiled, file, name, ( _, texture ) => loadTexture( texture ) );

	/// <summary>
	/// <see cref="Create(CompiledShader, MaterialFile, string, Func{string, GpuTexture})"/> with each texture by the shader
	/// variable the file names it for as well as its path.
	/// </summary>
	internal static ConvertedMaterial Create( CompiledShader compiled, MaterialFile file, string name, Func<string, string, GpuTexture> loadTexture )
	{
		var material = new ConvertedMaterial( compiled.Path, compiled.Material ) { DisplayName = name, File = file, Schema = compiled, rules = RulesFor( compiled, file.Shader ), textureLoader = loadTexture };
		material.Apply( file, loadTexture );
		return material;
	}

	/// <summary>
	/// Take a compiled material's new form in place, after its file changed on disk (its shader still this surface), so the
	/// draws holding it draw the new one: every field and texture from the file, then the features code set over it.
	/// Code overrides are reapplied against the incoming field definitions. Call between frames.
	/// </summary>
	public void Reload( CompiledShader compiled, MaterialFile file, Func<string, GpuTexture> loadTexture )
		=> Reload( compiled, file, RulesFor( compiled, file.Shader ), loadTexture );

	internal void Reload( CompiledShader compiled, MaterialFile file, FeatureRules rules, Func<string, GpuTexture> loadTexture )
	{
		Schema = compiled;
		var changedLayout = !ReferenceEquals( layout, compiled.Material );
		if ( changedLayout )
		{
			Program = null; // Don't draw the rebuilt record through the previous generation.
			SetLayout( compiled.Material );
			var described = Described( layout );
			RebuildRecord( layout.Size, described.Hash, described.States );
		}
		File = file;
		this.rules = rules;
		textureLoader = ( _, texture ) => loadTexture( texture );
		Volatile.Write( ref moduleAttributes, null );
		Apply( file, ( _, texture ) => loadTexture( texture ), reload: !changedLayout );
		if ( unsetFill is { } fill ) FillUnsetTextures( fill );
		if ( featuresSet is { } features ) SetFeatures( features );
		lock ( overrides )
		{
			foreach ( var (name, value) in overrides.ToArray() )
			{
				switch ( value )
				{
					case int integer: SetIntFields( name, integer ); break;
					case float[] floats: SetFloatFields( name, floats ); break;
					case GpuTexture texture: Set( name, texture ); break;
				}
			}
		}
	}

	/// <summary>
	/// Write a compiled material's fields and textures into the record.
	/// An unset field returns to zero. Textures are loaded by variable and path for the fields that take them.
	/// </summary>
	void Apply( MaterialFile file, Func<string, string, GpuTexture> loadTexture, bool reload = false )
	{
		// The material's features through the surface's rules, as native applies its shader's before drawing it
		var features = rules.IsEmpty ? null : rules.Apply( file.Ints );

		foreach ( var field in layout.Fields )
		{
			if ( field.IsTexture )
			{
				if ( Lookup( field, file.Textures, out var variable ) is { } texture && loadTexture( variable, texture ) is { } loaded && Takes( field, loaded ) ) SetTexture( field.Offset, loaded, field.Srgb );
				else if ( reload && GetTexture( field.Offset ) is not null ) SetTexture( field.Offset, null, field.Srgb );
				continue;
			}

			var value = field.Source == "ShaderVersion" ? new float[] { file.ShaderVersion } : Value( field, file ) ?? field.Default;
			if ( features is not null && field.Source is { } feature && file.Value( feature ) is not null && features.TryGetValue( feature, out var ruled ) ) value = [ruled];
			if ( value is null )
			{
				if ( !reload ) continue;
				value = new float[field.Components];
			}

			WriteField( field, value );
		}

		// Two-sided whether or not the surface has a field for it: no shader has to declare F_RENDER_BACKFACES
		TwoSided = Backfaces( features ?? file.Ints );
	}

	void WriteField( MaterialField field, ReadOnlySpan<float> values )
	{
		values = values[..Math.Min( field.Components, values.Length )];
		if ( field.Kind == MaterialFieldKind.Float )
		{
			Write( field.Offset, values );
			return;
		}

		Span<int> converted = stackalloc int[values.Length];
		for ( int i = 0; i < converted.Length; i++ )
			converted[i] = field.Kind == MaterialFieldKind.Bool ? (values[i] != 0 ? 1 : 0) : (int)MathF.Round( values[i] );
		WriteWords( field.Offset, converted );
	}

	/// <summary>Whether feature values turn <c>F_RENDER_BACKFACES</c> on.</summary>
	static bool Backfaces( IReadOnlyDictionary<string, int> values )
	{
		foreach ( var (name, value) in values ?? new Dictionary<string, int>() )
			if ( string.Equals( name, BackendMaterial.RenderBackfaces, StringComparison.OrdinalIgnoreCase ) ) return value != 0;
		return false;
	}

	/// <summary>
	/// The feature rules of <paramref name="compiled"/>'s module (<see cref="FeatureRules"/>, from its <c>MATERIAL_INPUTS</c>
	/// block) for a material of <paramref name="shader"/>: read with the shader's place in the surface's
	/// <c>[Source( "Shader: ..." )]</c> list (standard's complex, simple, generic), the first when it isn't in it. So a surface
	/// standing in for a deleted <c>.shader</c> carries that shader's rules itself. None when the module declares none.
	/// </summary>
	internal static FeatureRules RulesFor( CompiledShader compiled, string shader )
	{
		var index = compiled.Material.Fields.FirstOrDefault( f => f.ShaderNames is not null ) is { ShaderNames: { } names } ? Math.Max( 0, ShaderIndex( names, shader ) ) : 0;
		return ModuleOf( compiled.Path ) is { } module ? FeatureRules.Read( module, index ) : FeatureRules.None;
	}

	static readonly Dictionary<string, (DateTime Written, PassModule Module)> modules = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Read the module of the surface at <paramref name="path"/> ahead of its first material (<see cref="SurfaceShaders.Warm"/>).</summary>
	internal static void WarmModule( string path ) => ModuleOf( path );

	/// <summary>Whether the module of the surface at <paramref name="path"/> is read and current, for tests.</summary>
	internal static bool HasModule( string path )
	{
		lock ( modules ) return modules.TryGetValue( path, out var known ) && System.IO.File.Exists( path ) && known.Written == System.IO.File.GetLastWriteTimeUtc( path );
	}

	/// <summary>
	/// A surface's module (its material inputs generated from its struct, <see cref="SurfaceDeclarations"/>), read again when
	/// its file changes; null when it isn't a surface (or there's no file).
	/// </summary>
	static PassModule ModuleOf( string path )
	{
		if ( string.IsNullOrEmpty( path ) || !System.IO.File.Exists( path ) ) return null;
		var written = System.IO.File.GetLastWriteTimeUtc( path );
		lock ( modules )
		{
			if ( modules.TryGetValue( path, out var known ) && known.Written == written ) return known.Module;
		}

		var text = System.IO.File.ReadAllText( path );
		var module = ShaderDeclaration.Parse( text ).HasMaterial ? PassModule.FromText( Path.GetFullPath( path ), text, [Path.GetDirectoryName( Path.GetFullPath( path ) )] ) : null;
		if ( module is not null ) module.DerivedCacheFolder = KeptReadsFolder();
		lock ( modules ) modules[path] = (written, module);
		return module;
	}

	/// <summary>
	/// Where surfaces' modules keep what's read from them for materials between runs (<see cref="PassModule.DerivedCacheFolder"/>:
	/// the attributes and feature rules a load reads, which took its frames 190 ms of preprocessing on Construct): set by the
	/// first device's pass modules, null for this run only.
	/// </summary>
	internal static Func<string> ReadsFolder { get; set; }

	static string KeptReadsFolder()
	{
		try
		{
			return ReadsFolder?.Invoke();
		}
		catch ( InvalidOperationException )
		{
			// No content folder to keep them beside
			return null;
		}
	}

	static float[] Value( MaterialField field, MaterialFile file )
	{
		if ( field.ShaderNames is { } names ) return ShaderIndex( names, file.Shader ) is var index and >= 0 ? [index] : null;
		if ( field.Source is { } source ) return file.Value( source );
		foreach ( var name in Names( field ) )
		{
			if ( file.Value( name ) is { } value ) return value;
		}

		return null;
	}

	/// <summary>
	/// The variables a field is filled from, by <see cref="Prefixes"/> (<c>g_tColor</c>, <c>g_flColor</c>, ...), made once per
	/// field: every material of a surface looks each of its fields up by them.
	/// </summary>
	static string[] Names( MaterialField field ) => fieldNames.GetValue( field, static f => Array.ConvertAll( Prefixes, p => p + f.Name ) );

	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MaterialField, string[]> fieldNames = new();

	/// <summary>Where a material's <c>.shader</c> (<c>shaders/generic.shader</c>) is in a <c>[Source( "Shader: ..." )]</c> list; -1 when it isn't.</summary>
	static int ShaderIndex( IReadOnlyList<string> names, string shader )
	{
		if ( shader is null ) return -1;
		var name = Path.GetFileNameWithoutExtension( shader.Replace( '\\', '/' ) );
		for ( int i = 0; i < names.Count; i++ )
		{
			if ( string.Equals( names[i], name, StringComparison.OrdinalIgnoreCase ) ) return i;
		}

		return -1;
	}

	/// <summary>The textures the file gives the incoming schema's texture fields, by path.</summary>
	internal static IEnumerable<string> TexturesTaken( MaterialFile file, Sandbox.ShaderCompiler.MaterialLayout layout )
	{
		foreach ( var field in layout.Fields )
		{
			if ( field.IsTexture && Lookup( field, file.Textures, out _ ) is { } texture ) yield return texture;
		}
	}

	// The texture a field takes from a file's textures, with the variable that names it
	static string Lookup( MaterialField field, IReadOnlyDictionary<string, string> textures, out string variable )
	{
		variable = field.Source;
		if ( variable is not null ) return textures.TryGetValue( variable, out var named ) ? named : null;
		foreach ( var name in Names( field ) )
		{
			variable = name;
			if ( textures.TryGetValue( name, out var texture ) ) return texture;
		}

		// A numbered variant of it (g_tColor2), where the material's shader declared that one
		foreach ( var (numbered, texture) in textures )
		{
			variable = numbered;
			if ( Numbered( field, numbered ) ) return texture;
		}

		variable = null;
		return null;
	}
}
