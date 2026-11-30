using Borealis.Gpu.Vulkan;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Borealis.Gpu;

/// <summary>
/// What a lost device's report found, the parts worth a crash tag: the call that saw the loss (<c>vkQueueSubmit2</c>), the
/// driver's fault type (<c>WRITE_INVALID</c>; <c>none</c> when it reported no address, <c>unavailable</c> without
/// VK_EXT_device_fault), the shader Aftermath blamed (empty without one), and whether video memory was over or within 5% of
/// the driver's budget. As native's <c>GpuCrashSummary_t</c>.
/// </summary>
public readonly record struct GpuCrashSummary( string FailingCall, string FaultType, string Shader, bool VramOverBudget, bool VramNearBudget );

/// <summary>
/// A lost device's report (<see cref="Device.ReportLoss"/>): the one-line verdict first (<see cref="Conclusion"/>, the part
/// worth reading first and most likely to be lost to a truncating log), the whole report (<see cref="Diagnostics"/>, the
/// conclusion included), and what it found for the crash tags (<see cref="Summary"/>).
/// </summary>
public sealed class GpuCrashReport
{
	/// <summary>The whole report, the conclusion included, as native logged it and sent it in its <c>gpu_crash</c> breadcrumb.</summary>
	public string Diagnostics { get; init; }

	/// <summary>The verdict: what the evidence adds up to.</summary>
	public string Conclusion { get; init; }

	/// <summary>What the report found, for the crash tags and fingerprint.</summary>
	public GpuCrashSummary Summary { get; init; }
}

/// <summary>
/// The device-loss report native's Vulkan renderer sent (BuildGpuCrashReport and DumpGpuCrashDiagnostics), from what
/// Borealis.Gpu keeps: the failing call, adapter, driver and video memory, the driver's fault report with the resources the
/// fault addresses lay in, how far the GPU got in the lists it was given (the progress markers), NVIDIA's checkpoints,
/// the shaders Aftermath blamed, a conclusion, and the last texture uploads; then Borealis.Gpu's own record of the
/// submissions. Sent to the crash reporter as one <c>gpu_crash</c> breadcrumb with native's tags and fingerprints.
/// </summary>
public sealed unsafe partial class Device
{
	readonly ICrashReporter crashReporter;
	readonly string crashDumpFolder;

	/// <summary>Where the device's crash diagnostics go (<see cref="DeviceOptions.CrashReporter"/>), or null.</summary>
	public ICrashReporter CrashReporter => crashReporter;

	int lossReported;
	bool lossSending;
	GpuCrashReport lossReport;

	/// <summary>A lost device's report is in the crash reports at most once, however many times it's asked for.</summary>
	public bool LossReported => Volatile.Read( ref lossReported ) != 0;

	/// <summary>
	/// The breadcrumbs listed outstanding at most: a hang usually has a handful, and a full ring means the completion marker
	/// never landed, worth knowing but not worth thousands of lines. As native's.
	/// </summary>
	const int ReportedBreadcrumbs = 24;

	/// <summary>Completions listed per queue leading up to the loss: a corrupting operation can kill the GPU well after it ran.</summary>
	const int ReportedCompletions = 5;

	/// <summary>Matches listed per range kind (bound, taken back) for a fault address, as native's.</summary>
	const int ReportedAddressMatches = 4;

	/// <summary>What the breadcrumbs say happened, for the report's conclusion: native's <c>Outcome_t</c>.</summary>
	internal enum BreadcrumbOutcome
	{
		/// <summary>No markers, or nothing recorded.</summary>
		Unknown,

		/// <summary>Everything submitted completed: not a loss in our GPU work.</summary>
		AllWorkDone,

		/// <summary>No retained incomplete submission has a marker showing progress.</summary>
		StoppedDead,

		/// <summary>Some retained incomplete submissions have a marker showing progress.</summary>
		StalledInWork,
	}

	/// <summary>
	/// Build the device-loss report once the device is lost and, the first time, send it to the crash reporter as native did:
	/// one <c>gpu_crash</c> breadcrumb, the tags <c>gpu_crash_call</c>, <c>gpu_crash_fault</c>, <c>gpu_crash_shader</c>,
	/// <c>gpu_crash_shader_source</c>, <c>gpu_vram_over_budget</c>, <c>gpu_bindless_ring_lapped</c> and
	/// <c>gpu_bindless_ring_depth</c>, and the fingerprint (<c>gpu_crash</c> with <c>vram_over_budget</c>, the fault type
	/// and shader, or the fault type and failing call), then the report itself. <paramref name="shaderSource"/> says where
	/// the blamed shader was loaded from (<c>core</c> or <c>game</c>, null when it can't tell); without it the tag is left
	/// out. Null while the device isn't lost.
	/// </summary>
	public GpuCrashReport ReportLoss( Func<string, string> shaderSource = null )
	{
		var loss = Volatile.Read( ref lossDetails );
		if ( loss is null ) return null;
		lock ( lostLock )
		{
			if ( lossReport is null )
			{
				lossReport = BaseCrashReport( loss );
				try { lossReport = BuildCrashReport( loss ); }
				catch ( Exception e ) { NoteReportFailure( "GPU crash diagnostics unavailable", e ); }
			}
			if ( !LossReported && !lossSending && crashReporter is not null )
			{
				lossSending = true;
				try
				{
					SendCrashReport( lossReport, shaderSource, loss.Result );
					Volatile.Write( ref lossReported, 1 );
				}
				catch ( Exception e ) { NoteReportFailure( "GPU crash reporter failed", e ); }
				finally { lossSending = false; }
			}
			return lossReport;
		}
	}

	readonly object lostLock = new();

	static void NoteReportFailure( string message, Exception error )
	{
		// Trace listeners are external callbacks too.
		try { Trace.TraceError( "{0}: {1}", message, error ); }
		catch ( Exception ) { }
	}

	GpuCrashReport BaseCrashReport( LossDetails loss )
	{
		const string conclusion = "CONCLUSION: GPU device lost; detailed diagnostics unavailable.";
		return new()
		{
			Conclusion = conclusion,
			Diagnostics = $"{conclusion}\nFailing call: {loss.Call ?? "(unknown)"} -> {loss.Result ?? "(unknown)"}\nFrame: {loss.Frame}, queue: {loss.Queue}\nAdapter: {Adapter.Name}, driver {Adapter.DriverVersion}\n",
			Summary = new( FailingCall( loss ), "unavailable", null, false, false ),
		};
	}

	static string FailingCall( LossDetails loss )
	{
		var call = loss.Call ?? "unknown";
		var cut = call.AsSpan().IndexOfAny( '(', ' ' );
		return cut > 0 ? call[..cut] : call;
	}

	void SendCrashReport( GpuCrashReport report, Func<string, string> shaderSource, string result )
	{
		if ( crashReporter is not { } reporter ) return;
		var summary = report.Summary;

		// Optional metadata must not stop the report from reaching Send.
		var fault = string.IsNullOrEmpty( summary.FaultType ) ? "unavailable" : summary.FaultType;
		try
		{
			reporter.Breadcrumb( "gpu_crash", report.Diagnostics );
			var shader = string.IsNullOrEmpty( summary.Shader ) ? null : summary.Shader;
			reporter.SetTag( "gpu_crash_call", summary.FailingCall );
			reporter.SetTag( "gpu_crash_fault", fault );
			reporter.SetTag( "gpu_crash_shader", shader );
			if ( shader is not null && shaderSource is not null )
			{
				string source = null;
				try { source = shaderSource( shader ); }
				catch ( Exception e ) { NoteReportFailure( "GPU crash shader source lookup failed", e ); }
				reporter.SetTag( "gpu_crash_shader_source", source );
			}
			reporter.SetTag( "gpu_vram_over_budget", summary.VramOverBudget ? "yes" : summary.VramNearBudget ? "near" : "no" );
			reporter.SetTag( "gpu_bindless_ring_lapped", "no" );
			reporter.SetTag( "gpu_bindless_ring_depth", "1" );

			if ( summary.VramOverBudget ) reporter.SetFingerprint( "gpu_crash", "vram_over_budget" );
			else if ( shader is not null ) reporter.SetFingerprint( "gpu_crash", fault, shader );
			else reporter.SetFingerprint( "gpu_crash", fault, summary.FailingCall );
		}
		catch ( Exception e ) { NoteReportFailure( "GPU crash metadata could not be attached", e ); }

		reporter.Send( $"GPU crash: {summary.FailingCall} -> {result ?? "unknown"} ({fault})" );
	}

	/// <summary>Everything the device knows about its loss, in native's report's order. Reads only host memory and instance-level queries.</summary>
	GpuCrashReport BuildCrashReport( LossDetails loss )
	{
		var text = new StringBuilder();
		var hadFaultAddress = false;
		var memoryFault = false;

		text.Append( "GPU CRASH DIAGNOSTICS:\n" );

		// The recorded call carries its argument list, the tag only wants the function name
		var failingCall = FailingCall( loss );
		text.Append( $"Failing call: {(loss.Call ?? "(unknown)")} -> {loss.Result ?? "(unknown)"}\n" );
		text.Append( $"Frame: {loss.Frame}, queue: {(loss.Queue == QueueType.Compute ? "compute" : "graphics")}\n" );

		var (over, near) = AppendDeviceContext( text );
		text.Append( $"Diagnostics: device_fault={YesNo( faultReports )} breadcrumbs={YesNo( MarkerWords )} address_binding={YesNo( AddressReports || bufferAddresses )} nv_checkpoints={YesNo( Checkpoints )} aftermath={YesNo( aftermath is not null )}\n" );

		var faultType = AppendDeviceFaults( text, ref hadFaultAddress, ref memoryFault );
		var outcome = AppendBreadcrumbs( text );
		AppendRecentShaders( text );
		AppendCheckpoints( text );

		// Aftermath's dump comes on a driver thread some time after the loss is seen, so the report waits for it or it never names a shader
		string shader = null;
		if ( aftermath is { } nv && lostReturned )
		{
			var dump = nv.ReadCrashDump();
			var blamed = dump.Shaders;
			if ( blamed.Length > 0 )
			{
				shader = blamed[0];
				text.Append( "Potentially faulting shaders:\n" );
				for ( int i = 0; i < blamed.Length; i++ ) text.Append( $"  [{i}] {blamed[i]}\n" );
			}

			if ( dump.DirectoryEntry is not null ) text.Append( $"Aftermath GPU crash dump: {dump.DirectoryEntry}\n" );
			if ( dump.Json is not null ) text.Append( $"Aftermath GPU crash diagnostics: {dump.Json}\n" );
			if ( dump.Problem is not null ) text.Append( $"Aftermath: {dump.Problem}\n" );
		}

		// State what the evidence adds up to. An empty fault section plus an empty breadcrumb section is a real finding,
		// not a failure to collect data
		var conclusion = new StringBuilder( "CONCLUSION: " );
		if ( memoryFault )
		{
			conclusion.Append( "the GPU faulted on a memory address (see above). If no resource is named for it,\n"
				+ "relaunch with -borealisgpu-bufferaddresses so buffers' address ranges are kept too.\n" );
		}
		else if ( hadFaultAddress )
		{
			conclusion.Append( "the driver reported execution/unknown address information, not an invalid memory access.\n"
				+ "Recent-use lists may include the faulting shader/resources; inclusion alone does not establish a cause.\n" );
		}
		else if ( outcome == BreadcrumbOutcome.StoppedDead )
		{
			conclusion.Append( "none of the unfinished submissions in the retained breadcrumbs show progress.\n"
				+ "This does not establish when the GPU stopped or identify a cause.\n" );
		}
		else if ( outcome == BreadcrumbOutcome.StalledInWork )
		{
			conclusion.Append( "some retained submissions show progress but no recorded completion.\n"
				+ "The last recorded markers show where work was observed, not where the fault occurred.\n" );
		}
		else if ( outcome == BreadcrumbOutcome.AllWorkDone )
		{
			conclusion.Append( "no memory fault, and no unfinished work among the retained submitted breadcrumbs.\n"
				+ "That does not distinguish earlier GPU work from a presentation failure or an external reset/TDR.\n" );
		}
		else
		{
			conclusion.Append( "not enough was instrumented to localize this. Relaunch without -borealisgpu-nomarkers for\n"
				+ "breadcrumbs, or with -gpu_diagnostics for Aftermath's per-command detail on NVIDIA.\n" );
		}

		if ( diagnosticsConfigured )
		{
			conclusion.Append( "NOTE: Aftermath's instrumentation (-gpu_diagnostics) checkpoints every command and costs a large amount of\n"
				+ "performance. If frame times collapsed before this, the diagnostics may have caused the loss.\n" );
		}

		text.Append( conclusion );

		// After the localisation above so a long list can't push it out of a truncated report
		AppendRecentTextureUploads( text );

		// Borealis.Gpu's own record: the reason, its fault description, memory, each queue's timeline and the last submissions
		text.Append( $"[borealis_gpu] {LostReport ?? "detailed loss summary was not available yet"}\n" );

		return new GpuCrashReport
		{
			Diagnostics = text.ToString(),
			Conclusion = conclusion.ToString(),
			Summary = new GpuCrashSummary( failingCall, faultType, shader, over, near ),
		};
	}

	static string YesNo( bool value ) => value ? "yes" : "no";

	/// <summary>
	/// Adapter, driver and video memory state: without the memory numbers a device that simply ran out of video memory looks
	/// identical to a driver bug. Whether a device-local heap's usage is over its budget, or within 5% of it.
	/// </summary>
	(bool Over, bool Near) AppendDeviceContext( StringBuilder text )
	{
		var driver = new VkPhysicalDeviceDriverProperties { sType = VkStructureType.PhysicalDeviceDriverProperties };
		var properties = new VkPhysicalDeviceProperties2 { sType = VkStructureType.PhysicalDeviceProperties2, pNext = &driver };
		Instance.vkGetPhysicalDeviceProperties2( PhysicalDevice, &properties );
		text.Append( $"Adapter: {Adapter.Name} (vendor 0x{Adapter.VendorId:X4} device 0x{Adapter.DeviceId:X4})\n" );
		text.Append( $"Driver: {Utf8( driver.driverName, 256 )} {Utf8( driver.driverInfo, 256 )} (raw 0x{properties.properties.driverVersion:X8}), Vulkan {Adapter.ApiVersion}\n" );

		RefreshMemoryBudget();
		Span<MemoryHeapBudget> heaps = stackalloc MemoryHeapBudget[16];
		var count = Allocator.GetHeaps( heaps );
		bool over = false, near = false;
		foreach ( var heap in heaps[..count] )
		{
			var kind = heap.DeviceLocal ? "device local" : "host";
			if ( !memoryBudget )
			{
				text.Append( $"Memory heap {heap.Index} ({kind}): {heap.Size / 1048576.0:F0} MiB heap size (no VK_EXT_memory_budget)\n" );
				continue;
			}

			if ( heap.DeviceLocal && heap.Usage > heap.Budget ) over = true;
			else if ( heap.DeviceLocal && heap.Usage * 20 >= heap.Budget * 19 ) near = true;
			text.Append( $"Memory heap {heap.Index} ({kind}): {heap.Usage / 1048576.0:F0} MiB used of {heap.Budget / 1048576.0:F0} MiB budget, {heap.Size / 1048576.0:F0} MiB heap size\n" );
		}

		return (over, near);
	}

	/// <summary>
	/// The driver's VK_EXT_device_fault report in native's layout: its description, each fault address's range with the
	/// resources bound there now or lately, the vendor's records, and the vendor's binary written to disk for the vendor to
	/// decode. The fault type for the tag: the first address's (<c>WRITE_INVALID</c>), <c>none</c> with no address,
	/// <c>unavailable</c> without the report.
	/// </summary>
	string AppendDeviceFaults( StringBuilder text, ref bool hadAddress, ref bool memoryFault )
	{
		if ( !faultReports )
		{
			text.Append( "[device_faults] VK_EXT_device_fault not enabled - no fault address available\n" );
			return "unavailable";
		}

		if ( ReadFault() is not { } fault )
		{
			text.Append( "[device_faults] no report: the driver hasn't said the device is lost (a host timeout)\n" );
			return "unavailable";
		}

		if ( fault.Problem is not null )
		{
			text.Append( $"[device_faults] {fault.Problem}\n" );
			return "unavailable";
		}

		hadAddress = fault.Addresses.Length > 0;
		text.Append( $"[device_faults] {fault.Description} ({fault.Addresses.Length} addresses, {fault.Vendors.Length} vendor infos)\n" );
		var faultType = "none";
		for ( int i = 0; i < fault.Addresses.Length; i++ )
		{
			var (type, reported, precisionReported) = fault.Addresses[i];
			memoryFault |= type is 1 or 2 or 3;
			var name = FaultAddressTypeName( type );
			if ( i == 0 ) faultType = name.Replace( "VK_DEVICE_FAULT_ADDRESS_TYPE_", "" ).Replace( "_EXT", "" );

			// The reported address is only accurate to its precision, so report the range rather than implying an exact address
			var precision = Math.Max( precisionReported, 1UL );
			var lower = reported & ~(precision - 1);
			text.Append( $"  Address: 0x{reported:X16} (range 0x{lower:X16} - 0x{lower + precision - 1:X16}, precision 0x{precision:X}) : {name}\n" );
			AppendAddressMatches( text, lower, precision );
		}

		foreach ( var (description, code, data) in fault.Vendors ) text.Append( $"  Vendor: {description} (code:0x{code:X16} data:0x{data:X16})\n" );

		if ( fault.BinaryLength > 0 )
		{
			var path = WriteDump( "gpu_crash_dumps", "device_fault", ".bin", fault.Binary.AsSpan( 0, fault.BinaryLength ) );
			text.Append( path is not null ? $"  Vendor binary: {fault.BinaryLength} bytes written to {path}\n" : $"  Vendor binary: {fault.BinaryLength} bytes (failed to write to disk)\n" );
		}

		return faultType;
	}

	static string FaultAddressTypeName( int type ) => type switch
	{
		0 => "VK_DEVICE_FAULT_ADDRESS_TYPE_NONE_EXT",
		1 => "VK_DEVICE_FAULT_ADDRESS_TYPE_READ_INVALID_EXT",
		2 => "VK_DEVICE_FAULT_ADDRESS_TYPE_WRITE_INVALID_EXT",
		3 => "VK_DEVICE_FAULT_ADDRESS_TYPE_EXECUTE_INVALID_EXT",
		4 => "VK_DEVICE_FAULT_ADDRESS_TYPE_INSTRUCTION_POINTER_UNKNOWN_EXT",
		5 => "VK_DEVICE_FAULT_ADDRESS_TYPE_INSTRUCTION_POINTER_INVALID_EXT",
		6 => "VK_DEVICE_FAULT_ADDRESS_TYPE_INSTRUCTION_POINTER_FAULT_EXT",
		_ => $"VK_DEVICE_FAULT_ADDRESS_TYPE_{type}",
	};

	/// <summary>What the driver's fault report held, read once after it said the device is lost.</summary>
	sealed class FaultReport
	{
		public string Problem;
		public string Description = "";
		public (int Type, ulong Address, ulong Precision)[] Addresses = [];
		public (string Description, ulong Code, ulong Data)[] Vendors = [];
		public byte[] Binary;
		public int BinaryLength;
	}

	FaultReport faultReport;

	/// <summary>
	/// The driver's fault report, read the first time it's there (once a call has returned VK_ERROR_DEVICE_LOST); null while
	/// the driver hasn't said the device is lost. Kept, so the loss report and Borealis.Gpu's own description read it once.
	/// </summary>
	FaultReport ReadFault()
	{
		if ( faultReport is { } read ) return read;

		if ( !lostReturned ) return null;

		var report = new FaultReport();
		var counts = new VkDeviceFaultCountsEXT { sType = VkStructureType.DeviceFaultCountsExt };
		var result = Vk.vkGetDeviceFaultInfoEXT( Vk.Device, &counts, null );
		if ( result < 0 )
		{
			report.Problem = $"vkGetDeviceFaultInfoEXT (counts) failed: {VkName( result.ToString() )}";
			return faultReport = report;
		}

		const uint MaxEntries = 4096;
		const ulong MaxBinaryBytes = 16 * 1024 * 1024;
		counts.addressInfoCount = Math.Min( counts.addressInfoCount, MaxEntries );
		counts.vendorInfoCount = Math.Min( counts.vendorInfoCount, MaxEntries );
		counts.vendorBinarySize = faultVendorBinary ? Math.Min( counts.vendorBinarySize, MaxBinaryBytes ) : 0;
		var addresses = new VkDeviceFaultAddressInfoEXT[Math.Max( counts.addressInfoCount, 1u )];
		var vendors = new VkDeviceFaultVendorInfoEXT[Math.Max( counts.vendorInfoCount, 1u )];
		var binary = new byte[Math.Max( counts.vendorBinarySize, 1ul )];
		var info = new VkDeviceFaultInfoEXT { sType = VkStructureType.DeviceFaultInfoExt };
		fixed ( VkDeviceFaultAddressInfoEXT* a = addresses )
		fixed ( VkDeviceFaultVendorInfoEXT* v = vendors )
		fixed ( byte* b = binary )
		{
			info.pAddressInfos = a;
			info.pVendorInfos = v;
			info.pVendorBinaryData = counts.vendorBinarySize > 0 ? b : null;
			result = Vk.vkGetDeviceFaultInfoEXT( Vk.Device, &counts, &info );
		}

		if ( result < 0 )
		{
			report.Problem = $"vkGetDeviceFaultInfoEXT failed: {VkName( result.ToString() )}";
			return faultReport = report;
		}

		counts.addressInfoCount = Math.Min( counts.addressInfoCount, (uint)addresses.Length );
		counts.vendorInfoCount = Math.Min( counts.vendorInfoCount, (uint)vendors.Length );
		counts.vendorBinarySize = Math.Min( counts.vendorBinarySize, (ulong)binary.Length );

		report.Description = Marshal.PtrToStringUTF8( (nint)info.description ) ?? "";
		report.Addresses = new (int, ulong, ulong)[counts.addressInfoCount];
		for ( int i = 0; i < counts.addressInfoCount; i++ ) report.Addresses[i] = (addresses[i].addressType, addresses[i].reportedAddress, addresses[i].addressPrecision);
		report.Vendors = new (string, ulong, ulong)[counts.vendorInfoCount];
		for ( int i = 0; i < counts.vendorInfoCount; i++ )
		{
			fixed ( VkDeviceFaultVendorInfoEXT* v = &vendors[i] )
				report.Vendors[i] = (Marshal.PtrToStringUTF8( (nint)v->description ) ?? "", v->vendorFaultCode, v->vendorFaultData);
		}

		report.Binary = binary;
		report.BinaryLength = (int)counts.vendorBinarySize;
		return faultReport = report;
	}

	/// <summary>
	/// The ranges overlapping [<paramref name="address"/>, + <paramref name="range"/>) in native's layout: those bound there
	/// now, then those taken back from there lately, newest first, at most <see cref="ReportedAddressMatches"/> of each.
	/// </summary>
	void AppendAddressMatches( StringBuilder text, ulong address, ulong range )
	{
		if ( !AddressReports && !bufferAddresses )
		{
			text.Append( "    no address attribution: VK_EXT_device_address_binding_report not enabled\n" );
			return;
		}

		var end = address + range;
		var matches = 0;
		lock ( addressLock )
		{
			var bound = new List<AddressRange>();
			foreach ( var r in boundRanges.Values )
			{
				if ( r.Base < end && address < r.Base + r.Size ) bound.Add( r );
			}

			foreach ( var r in bound.OrderByDescending( r => r.Ticks ).Take( ReportedAddressMatches ) )
			{
				text.Append( $"    was bound: {ObjectTypeName( r.Type )} '{r.Name ?? "unnamed"}'{(r.Internal ? " (driver internal)" : "")} at 0x{r.Base:X16} + {r.Size} bytes (frame {r.Frame})\n" );
				matches++;
			}

			var unbound = 0;
			for ( int i = 0; i < unboundCount && unbound < ReportedAddressMatches; i++ )
			{
				var r = unboundRanges[(unboundNext - 1 - i + unboundRanges.Length) % unboundRanges.Length];
				if ( !(r.Base < end && address < r.Base + r.Size) ) continue;
				text.Append( $"    was UNBOUND: {ObjectTypeName( r.Type )} '{r.Name ?? "unnamed"}'{(r.Internal ? " (driver internal)" : "")} at 0x{r.Base:X16} + {r.Size} bytes (frame {r.Frame})\n" );
				unbound++;
			}

			matches += unbound;
			if ( matches == 0 ) text.Append( $"    no tracked address range covers this address ({boundRanges.Count} bound and {unboundCount} unbinds kept{(bufferAddresses ? ", buffers included" : ", buffers not reported: -borealisgpu-bufferaddresses notes them")})\n" );
		}

		if ( matches == 0 && Nearest( address, end ) is { Length: > 0 } nearest ) text.Append( $"    {nearest.TrimStart( ';', ' ' )}\n" );
	}

	/// <summary>A Vulkan object type as native's report wrote it: <c>VK_OBJECT_TYPE_IMAGE</c>.</summary>
	static string ObjectTypeName( VkObjectType type ) => VkName( "ObjectType" + type );

	/// <summary>A Vulkan enum's C# name in Vulkan's own spelling: <c>ErrorDeviceLost</c> as <c>VK_ERROR_DEVICE_LOST</c>.</summary>
	internal static string VkName( string pascal )
	{
		var name = new StringBuilder( "VK_" );
		for ( int i = 0; i < pascal.Length; i++ )
		{
			var c = pascal[i];
			if ( i > 0 && char.IsUpper( c ) && !char.IsUpper( pascal[i - 1] ) ) name.Append( '_' );
			name.Append( char.ToUpperInvariant( c ) );
		}

		return name.ToString();
	}

	/// <summary>
	/// The progress markers as native's breadcrumbs: each list is a breadcrumb that tracks completion (its markers all done),
	/// on its queue's lane. The newest completions per queue, then what was submitted and not finished, oldest first: REACHED
	/// where the GPU started it, QUEUED where it didn't. Lists still being recorded, never handed to the GPU, are counted, not
	/// listed. Each list's slot holds its own two words, so a queue finishing work can't look like it retired another's.
	/// </summary>
	internal BreadcrumbOutcome AppendBreadcrumbs( StringBuilder text )
	{
		if ( !MarkerWords )
		{
			text.Append( ProgressMarkers
				? "[breadcrumbs] none: the device has no VK_AMD_buffer_marker (see the checkpoints)\n"
				: "[breadcrumbs] none: progress markers are off (-borealisgpu-nomarkers, or the device has neither VK_AMD_buffer_marker nor NVIDIA's checkpoints)\n" );
			return BreadcrumbOutcome.Unknown;
		}

		var highest = MarkerLists;
		if ( highest == 0 )
		{
			text.Append( "[breadcrumbs] none recorded\n" );
			return BreadcrumbOutcome.Unknown;
		}

		var retained = new List<long>( MarkerSlots );
		foreach ( var trail in markerTrails )
		{
			var id = Volatile.Read( ref trail.Id );
			if ( id != 0 ) retained.Add( id );
		}
		retained.Sort();
		var completed = new List<(long Id, string Name)>[2] { new(), new() };
		var submittedOn = new bool[2];
		int reachedCount = 0, stalledCount = 0, held = 0, neverSubmitted = 0;
		var outstanding = new StringBuilder();
		var outstandingShaders = new List<(string Name, string Pipelines)>();

		foreach ( var id in retained )
		{
			var slot = (int)(id % MarkerSlots);
			var trail = markerTrails[slot];
			if ( Volatile.Read( ref trail.Id ) != id ) continue;
			var submitted = Volatile.Read( ref trail.Submitted );
			var heldNow = Volatile.Read( ref trail.Held );
			var lane = trail.Queue == QueueType.Compute ? 1 : 0;
			var count = Volatile.Read( ref trail.Count );
			var done = Volatile.Read( ref markerWords[slot * 2 + 1] );
			var reached = Volatile.Read( ref markerWords[slot * 2] );
			var name = trail.List;
			var frame = trail.Frame;
			var finished = count > 0 && done >= count;
			var show = submitted && !finished && reachedCount + stalledCount < ReportedBreadcrumbs;
			var markers = show ? DescribeMarkers( slot ) : null;
			var pipelines = show ? DescribePipelines( slot ) : null;
			Thread.MemoryBarrier();
			if ( Volatile.Read( ref trail.Id ) != id ) continue;

			if ( !submitted )
			{
				if ( heldNow ) held++;
				else neverSubmitted++;
				continue;
			}

			submittedOn[lane] = true;
			if ( finished )
			{
				completed[lane].Add( (id, name) );
				continue;
			}

			if ( reached > 0 ) reachedCount++;
			else stalledCount++;
			if ( pipelines is not null ) outstandingShaders.Add( (name, pipelines) );
			if ( show )
				outstanding.Append( $"  {id}  {(reached > 0 ? "REACHED " : "QUEUED  ")}  frame {frame}  {name ?? "(unnamed)"}{markers}  [{(lane == 1 ? "compute" : "graphics")}]\n" );
		}

		var total = reachedCount + stalledCount;
		lastOutstanding = outstandingShaders;
		text.Append( $"[breadcrumbs] {retained.Count} retained of {highest} slots requested, {total} submitted and incomplete ({reachedCount} reached by the GPU), {held} held, {neverSubmitted} not submitted\n" );
		for ( int lane = 0; lane < 2; lane++ )
		{
			var name = lane == 1 ? "compute" : "graphics";
			if ( completed[lane].Count > 0 )
			{
				for ( int i = completed[lane].Count - 1; i >= Math.Max( completed[lane].Count - ReportedCompletions, 0 ); i-- )
					text.Append( $"  {completed[lane][i].Id}  completed  {completed[lane][i].Name ?? "(unnamed)"}  [{name}]\n" );
			}
			else if ( !submittedOn[lane] ) text.Append( $"  no retained submitted breadcrumbs on {name}\n" );
			else text.Append( $"  nothing completed on {name} despite work being submitted\n" );
		}

		text.Append( outstanding );
		if ( total > ReportedBreadcrumbs ) text.Append( $"  ... {total - ReportedBreadcrumbs} more, newer than these, not shown\n" );
		if ( total == 0 ) return submittedOn[0] || submittedOn[1] ? BreadcrumbOutcome.AllWorkDone : BreadcrumbOutcome.Unknown;

		// The labels describe only outstanding submissions retained in the bounded ring.
		return reachedCount == 0 ? BreadcrumbOutcome.StoppedDead : BreadcrumbOutcome.StalledInWork;
	}

	// Pipeline names captured with the retained breadcrumb generation, oldest list first.
	List<(string Name, string Pipelines)> lastOutstanding;

	/// <summary>
	/// Native's <c>[recent_shaders]</c>: the pipelines bound in the lists the GPU hadn't finished, the last few of each list,
	/// where native listed every pipeline used in the last frames. They may include the faulting shader; inclusion alone
	/// doesn't make it the cause.
	/// </summary>
	void AppendRecentShaders( StringBuilder text )
	{
		if ( lastOutstanding is not { Count: > 0 } lists ) return;
		text.Append( "[recent_shaders] pipelines bound in lists without a recorded completion, oldest first; inclusion does not confirm a cause\n" );
		foreach ( var (name, pipelines) in lists )
			text.Append( $"  {name ?? "(unnamed)"}: {pipelines}\n" );
	}

	/// <summary>NVIDIA's checkpoints after a loss: for each queue, the last marker each stage of the GPU reached, by name.</summary>
	void AppendCheckpoints( StringBuilder text )
	{
		if ( !Checkpoints ) return;

		// Checkpoints may only be read once Vulkan has returned VK_ERROR_DEVICE_LOST.
		if ( !lostReturned )
		{
			text.Append( "Checkpoints: not read, the driver hasn't said the device is lost\n" );
			return;
		}

		foreach ( var queue in (DeviceQueue[])[graphicsQueue, computeQueue] )
		{
			uint count = 0;
			Vk.vkGetQueueCheckpointDataNV( queue.Handle, &count, null );
			if ( count > 0 )
			{
				var data = new VkCheckpointDataNV[count];
				for ( int i = 0; i < count; i++ ) data[i].sType = VkStructureType.CheckpointDataNv;
				fixed ( VkCheckpointDataNV* p = data ) Vk.vkGetQueueCheckpointDataNV( queue.Handle, &count, p );

				text.Append( $"Checkpoints ({(queue.Type == QueueType.Compute ? "compute" : "graphics")}):\n" );
				for ( int i = 0; i < count; i++ ) text.Append( $"  [{i}] {CheckpointStage( data[i].stage )} - {DescribeCheckpoint( (ulong)data[i].pCheckpointMarker )}\n" );
			}

			if ( computeQueue == graphicsQueue ) break;
		}
	}

	static string CheckpointStage( uint stage )
	{
		if ( (stage & 0x1) != 0 ) return "TOP_OF_PIPE (started)";
		if ( (stage & 0x2000) != 0 ) return "BOTTOM_OF_PIPE (completed)";
		if ( (stage & 0x800) != 0 ) return "COMPUTE_SHADER (in-flight)";
		if ( (stage & 0x80) != 0 ) return "FRAGMENT_SHADER (in-flight)";
		if ( (stage & 0x8) != 0 ) return "VERTEX_SHADER (in-flight)";
		return $"UNKNOWN (0x{stage:X})";
	}

	/// <summary>A checkpoint's list generation and marker number, resolved only while the matching trail is retained.</summary>
	string DescribeCheckpoint( ulong data )
	{
		if ( data == 0 ) return "(null)";
		var id = (long)(data >> 16);
		var slot = (int)(id % MarkerSlots);
		var number = (uint)(data & ushort.MaxValue);
		if ( id == 0 || markerTrails[slot] is not { } trail || Volatile.Read( ref trail.Id ) != id ) return $"(expired: 0x{data:X})";
		var name = number >= 1 && number <= Volatile.Read( ref trail.Count ) ? MarkerName( slot, number ) : "(unnamed)";
		var list = trail.List;
		var frame = trail.Frame;
		Thread.MemoryBarrier();
		if ( Volatile.Read( ref trail.Id ) != id ) return $"(expired: 0x{data:X})";
		return $"'{name}' (marker {number}) in {list ?? "(unnamed)"}, frame {frame}";
	}

	/// <summary>
	/// Write a crash dump under <see cref="DeviceOptions.CrashDumpFolder"/>'s <paramref name="folder"/>, numbered past those
	/// there (<c>device_fault_0.bin</c>): its full path, or null when there's no folder or it couldn't be written.
	/// </summary>
	internal string WriteDump( string folder, string name, string extension, ReadOnlySpan<byte> data )
	{
		if ( crashDumpFolder is null ) return null;
		try
		{
			var directory = System.IO.Path.Combine( crashDumpFolder, folder );
			System.IO.Directory.CreateDirectory( directory );
			for ( int i = 0; i < 1000; i++ )
			{
				var path = System.IO.Path.Combine( directory, $"{name}_{i}{extension}" );
				if ( System.IO.File.Exists( path ) ) continue;
				using var file = new System.IO.FileStream( path, System.IO.FileMode.CreateNew );
				file.Write( data );
				return path;
			}
		}
		catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException )
		{
		}

		return null;
	}

	//
	// Texture uploads: NVIDIA's copy engine faults land at the copy, so the report names the last textures written
	//

	/// <summary>One texture upload, for the report.</summary>
	struct TextureUploadRecord
	{
		public string Name;
		public ulong Image;
		public bool HasMemory, Dedicated;
		public int ImageMips, ImageLayers;
		public int Width, Height, Depth, Mips, Layers, Mip;
		public Format Format;
		public long Bytes;
		public ulong Frame;
	}

	const int TextureUploadRecords = 16;
	readonly TextureUploadRecord[] textureUploads = new TextureUploadRecord[TextureUploadRecords];
	long textureUploadCount;

	/// <summary>Note a texture upload for the loss report. Records can tear when two threads upload at once: it's crash context, not state.</summary>
	internal void RecordTextureUpload( string name, ulong image, bool hasMemory, bool dedicated, int imageMips, int imageLayers, int width, int height, int depth, int mips, int layers, int mip, Format format, long bytes )
	{
		var slot = (int)((ulong)(Interlocked.Increment( ref textureUploadCount ) - 1) % TextureUploadRecords);
		textureUploads[slot] = new TextureUploadRecord
		{
			Name = name,
			Image = image,
			HasMemory = hasMemory,
			Dedicated = dedicated,
			ImageMips = imageMips,
			ImageLayers = imageLayers,
			Width = width,
			Height = height,
			Depth = depth,
			Mips = mips,
			Layers = layers,
			Mip = mip,
			Format = format,
			Bytes = bytes,
			Frame = FrameNumber,
		};
	}

	void AppendRecentTextureUploads( StringBuilder text )
	{
		var count = Interlocked.Read( ref textureUploadCount );
		var shown = Math.Min( count, TextureUploadRecords );
		text.Append( $"[recent_texture_uploads] last {shown} of {count} CPU recorded texture uploads, newest first\n" );
		for ( long i = 0; i < shown; i++ )
		{
			var r = textureUploads[(int)((count - 1 - i) % TextureUploadRecords)];
			text.Append( $"  '{r.Name ?? ""}' frame {r.Frame}: {r.Width}x{r.Height}x{r.Depth} x{r.Layers} slices, mips {r.Mips} (mip {r.Mip}), format {r.Format}, {r.Bytes} bytes -> image 0x{r.Image:X} {r.ImageMips} mips {r.ImageLayers} slices, allocation={(r.HasMemory ? "yes" : "NONE")}{(r.Dedicated ? " dedicated" : "")}\n" );
		}
	}
}
