using Borealis.Gpu.Memory;
using Borealis.Gpu.Vulkan;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace Borealis.Gpu;

/// <summary>
/// Which resource a faulting GPU address belonged to. With VK_EXT_device_address_binding_report the driver says, through a
/// debug messenger, each GPU address range it binds and each it takes back: AMD's say it of each image bound to memory, as a
/// range of the memory block it's bound in, when it's bound (and when the block goes). The report comes during the
/// <c>vkBind*Memory</c> call, so the device names the range after what that thread is binding, and takes it back itself when
/// it frees that memory. It keeps the ranges bound now and the last ones taken back, so the device-loss report names what a
/// fault address lies in, or lay in before it was freed.
/// </summary>
public sealed unsafe partial class Device
{
	/// <summary>A GPU address range the driver bound, or took back, and what Borealis.Gpu was binding there.</summary>
	internal readonly record struct AddressRange( ulong Base, ulong Size, VkObjectType Type, string Name, bool Internal, ulong Frame, long Ticks );

	/// <summary>
	/// How many ranges taken back are kept for the report: a few frames' worth of a busy load; more with
	/// <see cref="BufferAddresses"/>, which a map change takes back by the ten thousand.
	/// </summary>
	const int UnboundKept = 8192, UnboundKeptWithBuffers = 131072;

	// Different objects and virtual ranges can overlap, including driver-internal ranges with the same base.
	readonly record struct RangeKey( VkObjectType Type, ulong Object, ulong Base, ulong Size, bool Internal );
	readonly Dictionary<RangeKey, AddressRange> boundRanges = new();
	AddressRange[] unboundRanges = new AddressRange[UnboundKept];
	int unboundNext, unboundCount;
	readonly object addressLock = new();

	// Most placements report just one range: only allocate a collection for additional ones.
	readonly record struct PlacementRanges( RangeKey First, HashSet<RangeKey> Extra );
	readonly Dictionary<(ulong Memory, ulong Offset), PlacementRanges> placedAt = new();

	internal readonly record struct BindingContext( Device Device, VkObjectType Type, ulong Object, string Name, ulong Memory, ulong Offset );
	[ThreadStatic] static BindingContext bindingContext;

	// The messenger the driver's binding reports come to: one of their own, made once the device has the extension
	ulong bindingMessenger;

	/// <summary>Whether the driver reports the address ranges it binds (the device was made with VK_EXT_device_address_binding_report).</summary>
	internal bool AddressReports { get; private set; }

	/// <summary>
	/// Whether each buffer's address range is noted for the report (<see cref="DeviceOptions.BufferAddresses"/>, the
	/// device made with buffer device addresses): drivers report only images' ranges.
	/// </summary>
	internal bool BufferAddresses
	{
		get => bufferAddresses;
		private set
		{
			bufferAddresses = value;
			if ( value && unboundRanges.Length < UnboundKeptWithBuffers ) unboundRanges = new AddressRange[UnboundKeptWithBuffers];
		}
	}

	bool bufferAddresses;

	/// <summary>Have the driver's address binding reports (information, of their own type) come to <see cref="DebugCallback"/>.</summary>
	void ListenForAddressBindings()
	{
		if ( Instance.vkCreateDebugUtilsMessengerEXT == null )
		{
			AddressReports = false;
			return;
		}

		var info = new VkDebugUtilsMessengerCreateInfoEXT
		{
			sType = VkStructureType.DebugUtilsMessengerCreateInfoExt,
			messageSeverity = Vulkan.Vk.SeverityVerbose | Vulkan.Vk.SeverityInfo | Vulkan.Vk.SeverityWarning | Vulkan.Vk.SeverityError,
			messageType = Vulkan.Vk.MessageDeviceAddressBinding,
			pfnUserCallback = &DebugCallback,
			pUserData = (void*)GCHandle.ToIntPtr( self ),
		};

		ulong handle;
		if ( Instance.vkCreateDebugUtilsMessengerEXT( Instance.Instance, &info, null, &handle ) == VkResult.Success ) bindingMessenger = handle;
		else AddressReports = false;
	}

	/// <summary>While a resource is bound to memory: what a binding report during the call names.</summary>
	internal readonly ref struct BindingScope( BindingContext previous, bool active )
	{
		public void Dispose()
		{
			if ( active ) bindingContext = previous;
		}
	}

	/// <summary>
	/// Name the binding reports this thread gets, until the scope ends, after a <paramref name="type"/> called <paramref name="name"/>
	/// bound to <paramref name="memory"/>.
	/// </summary>
	BindingScope BindingMemory( VkObjectType type, ulong handle, string name, in Allocation memory )
	{
		if ( !AddressReports ) return default;
		var previous = bindingContext;
		bindingContext = new( this, type, handle, name, memory.Memory, memory.Offset );
		return new BindingScope( previous, true );
	}

	/// <summary>Note a buffer's address range (<see cref="BufferAddresses"/>), once it's bound to <paramref name="memory"/>.</summary>
	void NoteBufferAddress( ulong buffer, string name, long size, in Allocation memory )
	{
		var info = new VkBufferDeviceAddressInfo { sType = VkStructureType.BufferDeviceAddressInfo, buffer = buffer };
		var address = Vk.vkGetBufferDeviceAddress( Vk.Device, &info );
		if ( address == 0 ) return;

		var range = new AddressRange( address, (ulong)size, VkObjectType.Buffer, name, false, FrameNumber, Stopwatch.GetTimestamp() );
		lock ( addressLock )
		{
			var key = new RangeKey( range.Type, buffer, range.Base, range.Size, false );
			boundRanges[key] = range;
			Place( (memory.Memory, memory.Offset), key );
		}
	}

	void Place( (ulong Memory, ulong Offset) at, RangeKey key )
	{
		if ( !placedAt.TryGetValue( at, out var keys ) ) placedAt.Add( at, new( key, null ) );
		else if ( keys.First != key )
		{
			if ( keys.Extra is null ) placedAt[at] = keys = keys with { Extra = new() };
			keys.Extra.Add( key );
		}
	}

	void RetireRange( RangeKey key )
	{
		if ( boundRanges.Remove( key, out var range ) ) TakeBack( range with { Frame = FrameNumber, Ticks = Stopwatch.GetTimestamp() } );
	}

	/// <summary>Free a resource's memory, taking back the range the driver reported (or <see cref="NoteBufferAddress"/> noted) for it.</summary>
	void FreeMemory( in Allocation memory )
	{
		if ( (AddressReports || bufferAddresses) && memory.Block is not null )
		{
			lock ( addressLock )
			{
				if ( placedAt.Remove( (memory.Memory, memory.Offset), out var keys ) )
				{
					RetireRange( keys.First );
					if ( keys.Extra is { } extra ) foreach ( var key in extra ) RetireRange( key );
				}
			}
		}

		Allocator.Free( memory );
	}

	/// <summary>Keep a range taken back for the report. Under the lock.</summary>
	void TakeBack( in AddressRange range )
	{
		unboundRanges[unboundNext] = range;
		unboundNext = (unboundNext + 1) % unboundRanges.Length;
		unboundCount = Math.Min( unboundCount + 1, unboundRanges.Length );
	}

	/// <summary>A binding report from the debug messenger: a range bound, or taken back.</summary>
	void NoteAddressBinding( VkDebugUtilsMessengerCallbackDataEXT* data )
	{
		VkDeviceAddressBindingCallbackDataEXT* binding = null;
		for ( var next = (VkBaseStructure*)data->pNext; next != null; next = (VkBaseStructure*)next->pNext )
		{
			if ( next->sType != VkStructureType.DeviceAddressBindingCallbackDataExt ) continue;
			binding = (VkDeviceAddressBindingCallbackDataEXT*)next;
			break;
		}

		if ( binding == null ) return;

		var objects = (VkDebugUtilsObjectNameInfoEXT*)data->pObjects;
		var isInternal = (binding->flags & 1) != 0;
		var reported = data->objectCount > 0 && objects != null ? objects[0] : default;
		var context = bindingContext;
		var scoped = context.Device == this && !isInternal && (reported.objectHandle == 0 || reported.objectType == context.Type && reported.objectHandle == context.Object);
		for ( uint i = 1; !scoped && context.Device == this && !isInternal && objects != null && i < data->objectCount; i++ )
			scoped = objects[i].objectType == context.Type && objects[i].objectHandle == context.Object;
		var type = scoped ? context.Type : reported.objectType;
		var key = new RangeKey( type, scoped ? context.Object : reported.objectHandle, binding->baseAddress, binding->size, isInternal );
		var range = new AddressRange( key.Base, key.Size, key.Type, scoped ? context.Name : null, isInternal, FrameNumber, Stopwatch.GetTimestamp() );

		lock ( addressLock )
		{
			if ( binding->bindingType == 0 )
			{
				boundRanges[key] = range;
				if ( scoped ) Place( (context.Memory, context.Offset), key );
				return;
			}

			// Taken back by the driver (its block freed): kept with what was bound there
			if ( boundRanges.Remove( key, out var bound ) ) range = range with { Name = bound.Name };
			TakeBack( range );
		}
	}

	/// <summary>Every range bound now, for the tests.</summary>
	internal AddressRange[] BoundRanges()
	{
		lock ( addressLock ) return [.. boundRanges.Values];
	}

	/// <summary>The latest range bound to a resource of that name now, or taken back from one (<paramref name="unbound"/>); null if none. For the tests.</summary>
	internal AddressRange? AddressRangeOf( string name, bool unbound )
	{
		lock ( addressLock )
		{
			if ( !unbound ) return boundRanges.Values.Where( r => r.Name == name ).OrderByDescending( r => r.Ticks ).Cast<AddressRange?>().FirstOrDefault();
			for ( int i = 0; i < unboundCount; i++ )
			{
				var range = unboundRanges[(unboundNext - 1 - i + unboundRanges.Length) % unboundRanges.Length];
				if ( range.Name == name ) return range;
			}

			return null;
		}
	}

	/// <summary>
	/// What the GPU addresses from <paramref name="address"/> to <paramref name="address"/> + <paramref name="precision"/>
	/// lie in: the ranges bound there now and taken back from there lately, newest first.
	/// </summary>
	internal string DescribeAddress( ulong address, ulong precision )
	{
		if ( !AddressReports && !bufferAddresses ) return "no address binding reports (VK_EXT_device_address_binding_report)";

		var end = address + Math.Max( precision, 1 );
		var found = new List<(AddressRange Range, bool Unbound)>();
		lock ( addressLock )
		{
			foreach ( var range in boundRanges.Values )
			{
				if ( range.Base < end && address < range.Base + range.Size ) found.Add( (range, false) );
			}

			for ( int i = 0; i < unboundCount; i++ )
			{
				var range = unboundRanges[(unboundNext - 1 - i + unboundRanges.Length) % unboundRanges.Length];
				if ( range.Base < end && address < range.Base + range.Size ) found.Add( (range, true) );
			}
		}

		if ( found.Count == 0 ) return $"in no range bound now or among the last {unboundCount} taken back ({(bufferAddresses ? "buffers included" : "buffers aren't reported: -borealisgpu-bufferaddresses notes them")}){Nearest( address, end )}";

		var lines = new List<string>();
		foreach ( var (range, unbound) in found.OrderByDescending( f => f.Range.Ticks ).Take( 6 ) ) lines.Add( Describe( range, unbound ) );
		if ( found.Count > 6 ) lines.Add( $"and {found.Count - 6} more" );
		return string.Join( "; ", lines );
	}

	/// <summary>A range for the report: what it was, where, and when it was bound or taken back.</summary>
	string Describe( in AddressRange range, bool unbound )
	{
		var ago = $"{Stopwatch.GetElapsedTime( range.Ticks ).TotalMilliseconds:F0} ms, {FrameNumber - Math.Min( FrameNumber, range.Frame )} frames ago";
		return $"{range.Type} '{range.Name ?? "unnamed"}'{(range.Internal ? " (the driver's own)" : "")} 0x{range.Base:X}+0x{range.Size:X}, {(unbound ? "taken back" : "bound")} {ago}";
	}

	/// <summary>
	/// For an address in no range: the ranges (bound now or taken back) ending nearest below it and starting nearest above,
	/// with how far, for a read past the end of a buffer.
	/// </summary>
	string Nearest( ulong address, ulong end )
	{
		(AddressRange Range, bool Unbound)? below = null, above = null;
		lock ( addressLock )
		{
			void Consider( in AddressRange range, bool unbound )
			{
				if ( range.Base + range.Size <= address && (below is not { } b || range.Base + range.Size > b.Range.Base + b.Range.Size) ) below = (range, unbound);
				if ( range.Base >= end && (above is not { } a || range.Base < a.Range.Base) ) above = (range, unbound);
			}

			foreach ( var range in boundRanges.Values ) Consider( range, false );
			for ( int i = 0; i < unboundCount; i++ ) Consider( unboundRanges[(unboundNext - 1 - i + unboundRanges.Length) % unboundRanges.Length], true );
		}

		var text = "";
		if ( below is { } under ) text += $"; nearest below ends 0x{address - (under.Range.Base + under.Range.Size):X} bytes before it: {Describe( under.Range, under.Unbound )}";
		if ( above is { } over ) text += $"; nearest above starts 0x{over.Range.Base - end:X} bytes after it: {Describe( over.Range, over.Unbound )}";
		return text;
	}
}
