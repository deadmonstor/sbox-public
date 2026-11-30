using System.Runtime.InteropServices;

namespace Borealis.Features;

/// <summary>
/// Sorts and packs clustered decals and extras (<c>CLightBinnerStandard::UploadLightingBuffers</c>, <c>Decals.hlsl</c>).
/// </summary>
internal sealed partial class LightBinnerFeature
{
	/// <summary>
	/// Native's <c>kMaxDecals</c>, and the decal slots per cluster the engine's <c>ClusteredCullingLayer</c> gives.
	/// </summary>
	public const int MaxDecals = 1024;
	const int MaxDecalsPerCluster = 64;

	static readonly StringToken DecalBufferName = new( "DecalsBuffer" );
	static readonly StringToken DecalExtraBufferName = new( "DecalsExtraDataBuffer" );

	/// <summary>
	/// 64-byte <c>GPUDecal</c>/<c>Decal</c> mirror (lightbinner_standard.h, Decals.hlsl).
	/// Stores negated position, conjugate rotation and reciprocal scale for world-to-unit-cube projection.
	/// </summary>
	[StructLayout( LayoutKind.Sequential, Pack = 4 )]
	internal struct GpuDecal
	{
		public Vector3 Position;
		public Vector4 Rotation;
		public Vector3 Scale;

		/// <summary>
		/// Colour, normal and RMO bindless indices, 16 bits each, then the colour's exponent and the attenuation angle.
		/// </summary>
		public ulong PackedTextureIndex;
		public uint SortOrder;
		public uint ExclusionBitMask;

		/// <summary>
		/// The tint's RGB mantissas, biased by 128 (the exponent is in <see cref="PackedTextureIndex"/>), and its alpha.
		/// </summary>
		public uint ColorTint;

		/// <summary>
		/// Byte offset of this decal's extras in <c>DecalsExtraDataBuffer</c>, or -1 for none.
		/// </summary>
		public int ExtraDataOffset;

		public const int NativeSize = 64;

		internal static void ValidateLayout()
		{
			var size = System.Runtime.CompilerServices.Unsafe.SizeOf<GpuDecal>();
			if ( size != NativeSize )
				throw new InvalidOperationException( $"GpuDecal is {size} bytes, native GPUDecal is {NativeSize}" );
		}
	}

	/// <summary>
	/// Native <c>GPUDecalExtraData</c>'s size: 13 words, read by byte offset (Decals.hlsl).
	/// </summary>
	const int ExtraWords = 13;
	const int AnimationWords = 9;

	readonly UploadRing<GpuDecal> decalRing = new( "Borealis decals" );
	readonly UploadRing<uint> decalExtraRing = new( "Borealis decal extras", GpuBuffer.UsageFlags.ByteAddress );
	GpuDecal[] decals = new GpuDecal[8];
	uint[] decalExtras = new uint[8 * ExtraWords];
	DecalObject[] decalObjects = new DecalObject[8];
	ulong[] decalKeys = new ulong[8];
	readonly PriorityQueue<DecalObject, ulong> decalSelection = new();
	int decalExtraWords;
	bool hasDecalAnimation;

	/// <summary>
	/// Decals binned for the current view.
	/// </summary>
	public int DecalCount { get; private set; }

	/// <summary>Visible decals not packed because the current view reached its decal limit.</summary>
	public int DecalsDropped { get; private set; }

	/// <summary>
	/// The binned decals, in the order they apply.
	/// </summary>
	internal ReadOnlySpan<DecalObject> Decals => decalObjects.AsSpan( 0, DecalCount );

	/// <summary>The decals as <see cref="PackDecals"/> packed them for the GPU, in the order they apply.</summary>
	internal ReadOnlySpan<GpuDecal> PackedDecals => decals.AsSpan( 0, DecalCount );

	/// <summary>
	/// Keep the highest paint orders when the view is full, then sort the retained decals in application order.
	/// </summary>
	void PrepareDecals( ReadOnlySpan<RenderObject> objects, List<int> visible )
	{
		DecalCount = 0;
		DecalsDropped = 0;
		var sequence = 0u;
		decalSelection.Clear();

		var span = CollectionsMarshal.AsSpan( visible );
		var kept = 0;
		foreach ( var index in span )
		{
			if ( objects[index] is not DecalObject decal )
			{
				span[kept++] = index;
				continue;
			}

			if ( !decal.Visible ) continue;
			var key = (ulong)decal.SortOrder << 32 | sequence++;
			if ( DecalCount < MaxDecals )
			{
				if ( DecalCount == decalObjects.Length )
				{
					Array.Resize( ref decalObjects, Math.Min( decalObjects.Length * 2, MaxDecals ) );
					Array.Resize( ref decalKeys, decalObjects.Length );
				}
				decalKeys[DecalCount] = key;
				decalObjects[DecalCount++] = decal;
				continue;
			}

			// For equal paint orders keep the earlier candidate; reverse the tie only in the eviction heap.
			DecalsDropped++;
			if ( decalSelection.Count == 0 )
			{
				for ( int i = 0; i < DecalCount; i++ ) decalSelection.Enqueue( decalObjects[i], decalKeys[i] ^ uint.MaxValue );
			}
			decalSelection.EnqueueDequeue( decal, key ^ uint.MaxValue );
		}

		CollectionsMarshal.SetCount( visible, kept );

		if ( decalSelection.Count > 0 )
		{
			for ( int i = 0; decalSelection.TryDequeue( out var decal, out var priority ); i++ )
			{
				decalKeys[i] = priority ^ uint.MaxValue;
				decalObjects[i] = decal;
			}
		}
		var keys = decalKeys.AsSpan( 0, DecalCount );
		for ( int i = 1; i < keys.Length; i++ )
		{
			if ( keys[i - 1] <= keys[i] ) continue;
			keys.Sort( decalObjects.AsSpan( 0, DecalCount ) );
			break;
		}

		// Don't keep removed decals alive
		decalObjects.AsSpan( DecalCount ).Clear();
	}

	/// <summary>
	/// Pack native decal data: sRGB colour, linear auxiliary textures and optional height/emission/sheet/mix/sampler extras.
	/// </summary>
	internal void PackDecals()
	{
		if ( decals.Length < DecalCount ) Array.Resize( ref decals, decalObjects.Length );
		var maxExtraWords = ExtraWords + AnimationWords;
		if ( decalExtras.Length < DecalCount * maxExtraWords ) Array.Resize( ref decalExtras, decalObjects.Length * maxExtraWords );
		decalExtraWords = 0;
		hasDecalAnimation = false;

		for ( int i = 0; i < DecalCount; i++ )
		{
			var decal = decalObjects[i];
			var transform = decal.Transform;
			var rotation = transform.Rotation;
			var scale = transform.Scale;

			var rgbe = decal.Tint.ToRgbe();
			var alpha = (uint)(byte)(decal.Tint.a * 255.0f);

			var colorIndex = ViewIndex( decal.Color, srgb: true );
			var normalIndex = ViewIndex( decal.Normal, srgb: false );
			var rmoIndex = ViewIndex( decal.RoughnessMetalnessOcclusion, srgb: false );
			var attenuation = (ulong)(byte)(decal.AttenuationAngle * 255.0f + 0.5f);

			ref var d = ref decals[i];
			d.Position = -transform.Position;
			d.Rotation = new( -rotation.x, -rotation.y, -rotation.z, rotation.w );
			d.Scale = new( 1.0f / scale.x, 1.0f / scale.y, 1.0f / scale.z );
			d.ColorTint = (uint)rgbe.r | (uint)rgbe.g << 8 | (uint)rgbe.b << 16 | alpha << 24;
			d.SortOrder = decal.SortOrder;
			d.ExclusionBitMask = decal.ExclusionBitMask;
			d.PackedTextureIndex = (colorIndex & 0xFFFF) | (normalIndex & 0xFFFF) << 16 | (rmoIndex & 0xFFFF) << 32 | (ulong)rgbe.a << 48 | attenuation << 56;
			d.ExtraDataOffset = -1;

			// GPUDecalExtraData, with its defaults
			var sheet = Vector4.Zero;
			uint sequence = 0xFFFFFF;
			var colorMix = 1.0f;
			uint heightIndex = 0;
			var parallax = 1.0f;
			var sampler = decal.SamplerIndex;
			uint emissionIndex = 0;
			var emissionEnergy = 1.0f;
			uint coverage = 0xFF;
			var hasExtra = decal.BlendMode != DecalBlendMode.Alpha || sampler >= 0;

			if ( decal.Height is { } height )
			{
				heightIndex = (uint)ViewIndex( height, srgb: false );
				parallax = decal.ParallaxStrength;
				var amount = (uint)(byte)(Math.Clamp( decal.CoverageAmount, 0, 1 ) * 255.0f + 0.5f);
				var range = (uint)(byte)(Math.Clamp( decal.CoverageRange, 0, 0.5f ) * 255.0f + 0.5f);
				coverage = amount | range << 8;
				hasExtra = true;
			}

			if ( decal.Emission is { } emission )
			{
				emissionIndex = (uint)ViewIndex( emission, srgb: false );
				emissionEnergy = MathF.Max( 0, decal.EmissionEnergy );
				hasExtra = true;
			}

			if ( decal.Color is { } color )
			{
				// A sheeted texture's frame data (GetSheetSequenceTextureData)
				var data = color.SheetData;
				if ( data != Vector4.Zero )
				{
					sheet = new( data.x, data.y, data.z, data.w );
					sequence = decal.SequenceIndex;
					hasExtra = true;
				}

				if ( decal.ColorMix < 1.0f )
				{
					colorMix = decal.ColorMix;
					hasExtra = true;
				}
			}

			if ( !hasExtra ) continue;

			d.ExtraDataOffset = decalExtraWords * 4;
			var extra = decalExtras.AsSpan( decalExtraWords, ExtraWords );
			extra[0] = BitConverter.SingleToUInt32Bits( sheet.x );
			extra[1] = BitConverter.SingleToUInt32Bits( sheet.y );
			extra[2] = BitConverter.SingleToUInt32Bits( sheet.z );
			extra[3] = BitConverter.SingleToUInt32Bits( sheet.w );
			extra[4] = sequence;
			extra[5] = BitConverter.SingleToUInt32Bits( colorMix );
			extra[6] = (uint)decal.BlendMode;
			extra[7] = heightIndex;
			extra[8] = BitConverter.SingleToUInt32Bits( parallax );
			extra[9] = unchecked((uint)sampler);
			extra[10] = emissionIndex;
			extra[11] = BitConverter.SingleToUInt32Bits( emissionEnergy );
			extra[12] = coverage;
			var animated = sequence != 0xFFFFFF;
			hasDecalAnimation |= animated;
			decalExtraWords += ExtraWords + (animated ? AnimationWords : 0);
		}
	}

	/// <summary>
	/// A texture's bindless index through its sRGB or linear 2D view - <c>GetTextureViewIndex</c>, as native packs decals - or 0
	/// for none, as native's is for an invalid handle: <c>Decals.hlsl</c> applies a map whose index isn't 0, so a decal without a
	/// normal or RMO map given the missing texture's index took its colour as normals and its black as occlusion.
	/// </summary>
	static ulong ViewIndex( GpuTexture texture, bool srgb ) => texture is null ? 0 : (ulong)(uint)texture.ViewIndex( srgb, TextureViewDimension.Texture2D );
}
