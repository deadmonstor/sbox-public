using Borealis.Gpu;
using System.Runtime.InteropServices;

namespace BorealisGpuTests;

/// <summary>
/// The crash diagnostics a device sends its crash reporter, through a fake one: a lost device's report with native's
/// <c>gpu_crash</c> breadcrumb, tags and fingerprints, the breadcrumbs naming the work in flight in a forced hang, the
/// <c>vk_alloc_*</c> tags of an allocation out of memory, a startup failure's GPUs and what they lacked, and the driver
/// call in a thread's crash context.
/// </summary>
[TestClass]
[DoNotParallelize]
public class CrashReportTests
{
	/// <summary>A crash reporter that keeps what it's given.</summary>
	sealed unsafe class FakeReporter : ICrashReporter, IDisposable
	{
		public readonly Dictionary<string, string> Tags = new();
		public readonly List<(string Category, string Text)> Breadcrumbs = new();
		public readonly List<(string Message, bool Exiting, string[] Fingerprint)> Sent = new();
		public string[] Fingerprint;
		public bool ThrowOnCrashTags;
		public bool FailNextSend;
		public readonly nint Context = (nint)NativeMemory.AllocZeroed( 256 );
		public readonly nint LayoutCount = (nint)NativeMemory.AllocZeroed( 4 );

		public void SetTag( string key, string value )
		{
			if ( ThrowOnCrashTags && key.StartsWith( "gpu_crash_", StringComparison.Ordinal ) ) throw new InvalidOperationException( "Crash metadata failed" );
			lock ( Tags )
			{
				if ( value is null ) Tags.Remove( key );
				else Tags[key] = value;
			}
		}

		public void Breadcrumb( string category, string text )
		{
			lock ( Breadcrumbs ) Breadcrumbs.Add( (category, text) );
		}

		public void SetFingerprint( string part1, string part2 = null, string part3 = null ) => Fingerprint = new[] { part1, part2, part3 }.Where( p => p is not null ).ToArray();

		public void Send( string message, bool exiting = true )
		{
			if ( FailNextSend )
			{
				FailNextSend = false;
				throw new InvalidOperationException( "Crash sink is temporarily unavailable" );
			}
			lock ( Sent ) Sent.Add( (message, exiting, Fingerprint) );
		}

		public nint ThreadCrashContext() => Context;

		public nint PipelineLayoutCreates() => LayoutCount;

		public string Tag( string key )
		{
			lock ( Tags ) return Tags.GetValueOrDefault( key );
		}

		public string Crumb( string category )
		{
			lock ( Breadcrumbs ) return Breadcrumbs.LastOrDefault( b => b.Category == category ).Text;
		}

		public void Dispose()
		{
			NativeMemory.Free( (void*)Context );
			NativeMemory.Free( (void*)LayoutCount );
		}
	}

	/// <summary>
	/// A device lost in <c>vkQueueSubmit2</c> sends native's report once: one <c>gpu_crash</c> breadcrumb with the report
	/// (its sections and conclusion), the <c>gpu_crash_*</c>, <c>gpu_vram_over_budget</c> and bindless ring tags, and the
	/// fingerprint of the fault type and failing call; the adapter's <c>gpu_vendor</c> is tagged when the device is made.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void LostDeviceSendsNativesTagsAndFingerprint()
	{
		WithDevice( ( device, reporter ) =>
		{
			Assert.AreEqual( Device.VendorTag( device.Adapter.VendorId ), reporter.Tag( "gpu_vendor" ) );

			device.Wait( device.Submit( device.BeginCommandList( QueueType.Graphics, "Finished list" ) ) );
			device.MarkLost( "Lost on purpose", call: "vkQueueSubmit2 (3 lists)", result: "VK_ERROR_DEVICE_LOST" );
			var report = device.ReportLoss( shader => "core" );

			Assert.AreEqual( "vkQueueSubmit2", report.Summary.FailingCall );
			Assert.AreEqual( "vkQueueSubmit2", reporter.Tag( "gpu_crash_call" ) );
			Assert.AreEqual( "unavailable", reporter.Tag( "gpu_crash_fault" ) );
			Assert.IsNull( reporter.Tag( "gpu_crash_shader" ) );
			Assert.IsNull( reporter.Tag( "gpu_crash_shader_source" ) );
			Assert.AreEqual( "no", reporter.Tag( "gpu_vram_over_budget" ) );
			Assert.AreEqual( "no", reporter.Tag( "gpu_bindless_ring_lapped" ) );
			Assert.AreEqual( "1", reporter.Tag( "gpu_bindless_ring_depth" ) );
			CollectionAssert.AreEqual( new[] { "gpu_crash", "unavailable", "vkQueueSubmit2" }, reporter.Fingerprint );

			var crumb = reporter.Crumb( "gpu_crash" );
			StringAssert.StartsWith( crumb, "GPU CRASH DIAGNOSTICS:\nFailing call: vkQueueSubmit2 (3 lists) -> VK_ERROR_DEVICE_LOST\n" );
			StringAssert.Contains( crumb, $"Adapter: {device.Adapter.Name} (vendor 0x{device.Adapter.VendorId:X4} device 0x{device.Adapter.DeviceId:X4})" );
			StringAssert.Contains( crumb, "Memory heap 0 (" );
			StringAssert.Contains( crumb, "[device_faults]" );
			StringAssert.Contains( crumb, "[breadcrumbs]" );
			StringAssert.Contains( crumb, "CONCLUSION: " );
			StringAssert.Contains( crumb, "[recent_texture_uploads]" );
			StringAssert.Contains( crumb, "[borealis_gpu] Lost on purpose" );
			Assert.AreEqual( report.Diagnostics, crumb );

			Assert.AreEqual( 1, reporter.Sent.Count );
			Assert.IsTrue( reporter.Sent[0].Exiting );

			// Asked again (each frame's check, a present that fails), it isn't sent again
			Assert.AreSame( report, device.ReportLoss() );
			Assert.AreEqual( 1, reporter.Sent.Count );
		} );
	}

	/// <summary>Video memory over the driver's budget when the device is lost groups as native's did: <c>gpu_crash</c>, <c>vram_over_budget</c>.</summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void LostOverBudgetGroupsAsVramOverBudget()
	{
		WithDevice( ( device, reporter ) =>
		{
			// The artificial budget of 1 MiB: what the device holds already is over it
			device.MemoryBudgetLimit = 1 << 20;
			device.MarkLost( "Lost on purpose", call: "vkWaitSemaphores", result: "VK_ERROR_DEVICE_LOST" );
			var report = device.ReportLoss();

			Assert.IsTrue( report.Summary.VramOverBudget );
			Assert.AreEqual( "yes", reporter.Tag( "gpu_vram_over_budget" ) );
			CollectionAssert.AreEqual( new[] { "gpu_crash", "vram_over_budget" }, reporter.Fingerprint );
		} );
	}

	/// <summary>
	/// A forced hang: a graphics list waits for a compute value nothing signals, so the host's timeout takes the device as
	/// lost. The breadcrumbs list the stalled list as submitted but never started (QUEUED), the one before it as completed,
	/// and the conclusion limits its diagnosis to the retained work; the failing call is the host's timeout.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void ForcedHangNamesTheWorkInFlight()
	{
		WithDevice( ( device, reporter ) =>
		{
			device.Wait( device.Submit( device.BeginCommandList( QueueType.Graphics, "Before the hang" ) ) );
			var buffer = device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Used by the stalled list" } );
			var stalled = DeviceLostTests.Stall( device, buffer );
			if ( stalled is not { } stall )
			{
				Assert.Inconclusive( "No separate compute queue" );
				return;
			}

			try
			{
				device.HangSeconds = 1;
				for ( int i = 0; i < device.FramesInFlight + 1 && !device.IsLost; i++ ) device.BeginFrame();
				Assert.IsTrue( device.IsLost );

				var report = device.ReportLoss();
				Assert.AreEqual( "host_timeout", reporter.Tag( "gpu_crash_call" ) );
				var crumb = reporter.Crumb( "gpu_crash" );
				StringAssert.Matches( crumb, new System.Text.RegularExpressions.Regex( @"\n  \d+  QUEUED    frame \d+  Stalled.*\[graphics\]\n" ) );
				StringAssert.Matches( crumb, new System.Text.RegularExpressions.Regex( @"\n  \d+  completed  Before the hang  \[graphics\]\n" ) );
				StringAssert.Contains( report.Conclusion, "none of the unfinished submissions in the retained breadcrumbs show progress" );
			}
			finally
			{
				DeviceLostTests.SignalStall( device, stall );
			}
		}, markers: true );
	}

	/// <summary>
	/// A list the GPU stopped part way through (its front end reached a marker the work before it never finished) is
	/// REACHED in the breadcrumbs, with the marker it didn't finish and the pipelines it bound. The verdict must not
	/// claim that this identifies the faulting operation.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void ListStoppedPartWayIsReportedWithoutBlamingIt()
	{
		WithDevice( ( device, reporter ) =>
		{
			using var stream = typeof( BorealisGpuSample.SampleScene ).Assembly.GetManifestResourceStream( "pattern.cs.spv" );
			var spirv = new byte[stream.Length];
			stream.ReadExactly( spirv );
			var pipeline = device.CreateComputePipeline( new ComputePipelineInfo { Shader = device.CreateShader( spirv, "pattern" ), Entry = "MainCs", Name = "Pattern pipeline" } );

			var stuck = device.BeginCommandList( QueueType.Graphics, "Stuck list" );
			stuck.Marker( "draw one" );
			stuck.SetPipeline( pipeline );
			stuck.Marker( "draw two" );
			device.Wait( device.Submit( stuck ) );
			device.SetMarkerProgress( stuck.MarkerSlot, 3, 2 );

			device.MarkLost( "Lost on purpose", call: "vkQueueSubmit2", result: "VK_ERROR_DEVICE_LOST" );
			var report = device.ReportLoss();
			var crumb = reporter.Crumb( "gpu_crash" );
			StringAssert.Matches( crumb, new System.Text.RegularExpressions.Regex( @"\n  \d+  REACHED   frame \d+  Stuck list.*first not done 'draw two'.*\[graphics\]\n" ) );
			StringAssert.Contains( report.Conclusion, "some retained submissions show progress but no recorded completion" );
			StringAssert.Contains( report.Conclusion, "not where the fault occurred" );

			// Native's recent shaders: the pipelines bound in the lists the GPU hadn't finished
			StringAssert.Contains( crumb, "[recent_shaders]" );
			StringAssert.Contains( crumb, "\n  Stuck list: Pattern pipeline\n" );
		}, markers: true );
	}

	[TestMethod]
	[Timeout( 60_000 )]
	public void CrashMetadataFailureDoesNotSuppressSendAndFailedSendCanRetry()
	{
		WithDevice( ( device, reporter ) =>
		{
			reporter.ThrowOnCrashTags = true;
			reporter.FailNextSend = true;
			device.MarkLost( "Lost on purpose", call: "vkQueueSubmit2" );

			var report = device.ReportLoss();
			Assert.IsFalse( reporter.FailNextSend, "metadata failure must not suppress Send" );
			Assert.IsFalse( device.LossReported );
			Assert.AreSame( report, device.ReportLoss() );
			Assert.IsTrue( device.LossReported );
			Assert.AreEqual( 1, reporter.Sent.Count );
		} );
	}

	/// <summary>
	/// A buffer and then a texture that can't have memory (video memory and the system memory retry both refused) set
	/// native's <c>vk_alloc_*</c> tags with their pools and results and a <c>gpu_alloc</c> breadcrumb naming the resource;
	/// the first is sent as a report of its own (the process goes on), later ones only tag.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void AllocationFailureSetsNativesTags()
	{
		WithDevice( ( device, reporter ) =>
		{
			device.Allocator.RefuseAllForTests = true;
			var thrown = Assert.ThrowsException<GpuException>( () => device.CreateBuffer( new BufferInfo { Size = 80 << 20, Usage = BufferUsage.Vertex, Memory = MemoryLocation.Device, Name = "Too big vertices" } ) );
			Assert.AreEqual( (int)Borealis.Gpu.Vulkan.VkResult.ErrorOutOfHostMemory, thrown.Result );

			Assert.AreEqual( "vkAllocateMemory", reporter.Tag( "vk_alloc_call" ) );
			Assert.AreEqual( "vb", reporter.Tag( "vk_alloc_pool" ) );
			Assert.AreEqual( "VK_ERROR_OUT_OF_DEVICE_MEMORY", reporter.Tag( "vk_alloc_result" ) );
			Assert.AreEqual( "VK_ERROR_OUT_OF_HOST_MEMORY", reporter.Tag( "vk_alloc_fallback" ) );
			Assert.AreEqual( "64-256MB", reporter.Tag( "vk_alloc_size" ) );
			Assert.AreEqual( "yes", reporter.Tag( "vk_alloc_dedicated" ) );
			CollectionAssert.Contains( new[] { "ok", "near", "over", "no_budget", "unknown" }, reporter.Tag( "vk_alloc_vram" ) );
			// Windows' commit charge, as native logged it; elsewhere unknown, as native's was
			if ( OperatingSystem.IsWindows() ) CollectionAssert.Contains( new[] { "<1GB", "1-4GB", ">=4GB" }, reporter.Tag( "vk_alloc_commit" ) );
			else Assert.AreEqual( "unknown", reporter.Tag( "vk_alloc_commit" ) );
			Assert.IsNotNull( reporter.Tag( "vk_alloc_frame_age" ) );
			Assert.AreEqual( "<8", reporter.Tag( "vk_alloc_frames_behind" ) );
			Assert.AreEqual( "<256MB", reporter.Tag( "vk_alloc_staging" ) );
			StringAssert.StartsWith( reporter.Crumb( "gpu_alloc" ), "vkAllocateMemory failed for 'Too big vertices' (vb pool): 80.00 MiB" );
			StringAssert.Contains( reporter.Crumb( "gpu_alloc" ), "video memory VK_ERROR_OUT_OF_DEVICE_MEMORY, system memory retry VK_ERROR_OUT_OF_HOST_MEMORY" );
			Assert.AreEqual( 1, reporter.Sent.Count );
			Assert.AreEqual( "vkAllocateMemory failed - out of video and system memory", reporter.Sent[0].Message );
			Assert.IsFalse( reporter.Sent[0].Exiting );

			var target = TextureInfo.Texture2D( 64, 64, Format.RGBA8Unorm, name: "Refused target" );
			target.Usage |= TextureUsage.ColorTarget;
			Assert.ThrowsException<GpuException>( () => device.CreateTexture( target ) );
			Assert.AreEqual( "render_target", reporter.Tag( "vk_alloc_pool" ) );
			Assert.AreEqual( "<1MB", reporter.Tag( "vk_alloc_size" ) );
			Assert.AreEqual( "no", reporter.Tag( "vk_alloc_dedicated" ) );
			StringAssert.StartsWith( reporter.Crumb( "gpu_alloc" ), "vkAllocateMemory failed for 'Refused target' (render_target pool)" );
			Assert.AreEqual( 1, reporter.Sent.Count );
			Assert.AreEqual( 2, device.AllocationFailures );
			device.Allocator.RefuseAllForTests = false;
		} );
	}

	/// <summary>
	/// A device that can't be made because no GPU has what it needs says so with each GPU it turned down (name, vendor,
	/// device ID, driver version) and what that one lacked, and its report tags the first and groups by what was missing.
	/// </summary>
	[TestMethod]
	public void StartupFailureNamesEachGpuAndWhatItLacked()
	{
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		var thrown = Assert.ThrowsException<GpuException>( () => Device.Create( new DeviceOptions { ApplicationName = "Borealis.Gpu.Test", Presentation = false, RejectAdaptersForTests = true } ) );
		Assert.AreEqual( "adapter", thrown.Stage );
		if ( thrown.Adapters.Count == 0 ) Missing.Gpu( thrown.Message );

		var first = thrown.Adapters[0];
		Assert.IsFalse( string.IsNullOrEmpty( first.Name ) );
		Assert.AreNotEqual( 0u, first.VendorId );
		Assert.IsFalse( string.IsNullOrEmpty( first.DriverVersion ) );
		Assert.AreEqual( "rejected for a test", first.Missing );

		using var reporter = new FakeReporter();
		Device.ReportStartupFailure( thrown.Stage, thrown.Message, thrown.Adapters, reporter );
		Assert.AreEqual( "adapter", reporter.Tag( "gpu_startup_failure" ) );
		Assert.AreEqual( Device.VendorTag( first.VendorId ), reporter.Tag( "gpu_vendor" ) );
		Assert.AreEqual( $"0x{first.VendorId:X4}:0x{first.DeviceId:X4}", reporter.Tag( "gpu_device_id" ) );
		Assert.AreEqual( first.DriverVersion, reporter.Tag( "gpu_driver" ) );
		CollectionAssert.AreEqual( new[] { "gpu_startup", "adapter", "rejected for a test" }, reporter.Fingerprint );
		StringAssert.Contains( reporter.Crumb( "gpu_startup" ), $"Adapter: {first.Name} (vendor 0x{first.VendorId:X4} device 0x{first.DeviceId:X4}), driver {first.DriverVersion}" );
		Assert.AreEqual( 1, reporter.Sent.Count );
	}

	/// <summary>While the device is in a driver call its thread's crash context names it and the shader it makes, and empties after; pipeline layouts being made are counted.</summary>
	[TestMethod]
	public unsafe void CrashContextNamesTheCall()
	{
		WithDevice( ( device, reporter ) =>
		{
			var context = (Device.GraphicsCrashContext*)reporter.Context;
			using ( device.InCall( "vkCreateGraphicsPipelines"u8, "shaders/test.shader MainVs" ) )
			{
				Assert.AreEqual( "vkCreateGraphicsPipelines", Marshal.PtrToStringUTF8( (nint)context->Call ) );
				Assert.AreEqual( "shaders/test.shader MainVs", Marshal.PtrToStringUTF8( (nint)context->Shader ) );
				using ( device.MakingLayout() ) Assert.AreEqual( 1, *(int*)reporter.LayoutCount );
			}

			Assert.IsTrue( context->Call == null );
			Assert.AreEqual( 0, context->Shader[0] );
			Assert.AreEqual( 0, *(int*)reporter.LayoutCount );
		} );
	}

	/// <summary>A destroyed buffer used again tags <c>render_resource_stale</c> with its kind, as native's stale render resource did, and still throws.</summary>
	[TestMethod]
	public void StaleHandleTagsRenderResourceStale()
	{
		WithDevice( ( device, reporter ) =>
		{
			var buffer = device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Memory = MemoryLocation.Upload, Name = "Destroyed" } );
			device.Destroy( buffer );
			device.WaitIdle();
			for ( int i = 0; i <= device.FramesInFlight; i++ ) device.BeginFrame();

			Assert.ThrowsException<ArgumentException>( () => device.WriteBuffer( buffer, new byte[4] ) );
			Assert.AreEqual( "buffer", reporter.Tag( "render_resource_stale" ) );
			StringAssert.StartsWith( reporter.Crumb( "render_resource" ), "buffer " );
		} );
	}

	/// <summary>A command list recorded into after it was submitted tags <c>vk_cmdbuf_corrupt</c>, as native's command buffer canary did, and still throws.</summary>
	[TestMethod]
	public void SubmittedListUsedAgainTagsCmdbufCorrupt()
	{
		WithDevice( ( device, reporter ) =>
		{
			var buffer = device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Filled" } );
			var list = device.BeginCommandList( QueueType.Graphics, "Submitted list" );
			device.Wait( device.Submit( list ) );

			Assert.ThrowsException<InvalidOperationException>( () => list.FillBuffer( buffer, 1 ) );
			Assert.AreEqual( "submitted", reporter.Tag( "vk_cmdbuf_corrupt" ) );
			StringAssert.Contains( reporter.Crumb( "vk_cmdbuf" ), "'Submitted list'" );
		} );
	}

	/// <summary>
	/// No texture slot left sends one report grouped as native's texture manager out of space, naming the largest groups of
	/// textures by folder, and clears the fingerprint after it, as the process goes on.
	/// </summary>
	[TestMethod]
	public void TexturesOutOfSpaceNamesTheLargestGroups()
	{
		WithDevice( ( device, reporter ) =>
		{
			foreach ( var name in (string[])["materials/rock/a.vtex", "materials/rock/b.vtex", "materials/rock/c.vtex", "models/crate/d.vtex"] )
				device.CreateTexture( TextureInfo.Texture2D( 1, 1, Format.RGBA8Unorm, name: name ) );

			var text = device.TexturesOutOfSpace( "out of texture slots for a test" );
			StringAssert.Contains( text, "'materials/rock' 3;" );
			StringAssert.Contains( text, "'models/crate' 1;" );
			Assert.AreEqual( 1, reporter.Sent.Count );
			CollectionAssert.AreEqual( new[] { "texture_manager_out_of_space" }, reporter.Sent[0].Fingerprint );
			Assert.IsFalse( reporter.Sent[0].Exiting );
			Assert.AreEqual( 0, reporter.Fingerprint.Length );
			Assert.AreEqual( text, reporter.Crumb( "texture_manager" ) );

			device.TexturesOutOfSpace( "again" );
			Assert.AreEqual( 1, reporter.Sent.Count );
		}, expectedErrors: ["Borealis.Gpu.TexturesOutOfSpace"] );
	}

	/// <summary>
	/// A real device loss: a dispatch writing through an address nothing is mapped at (<see cref="Device.ForceGpuFault"/>).
	/// The report decodes the driver's fault (a memory fault, the address's range, the resources near it), names the
	/// faulting list among the breadcrumbs and, on NVIDIA, the checkpoints. Only with <c>BOREALIS_GPU_REAL_FAULT=1</c>: it
	/// loses the device for real, which can take other processes' devices with it on some drivers.
	/// </summary>
	[TestMethod]
	[Timeout( 300_000 )]
	public void RealFaultIsDecoded()
	{
		if ( Environment.GetEnvironmentVariable( "BOREALIS_GPU_REAL_FAULT" ) != "1" ) Assert.Inconclusive( "Loses the device for real: BOREALIS_GPU_REAL_FAULT=1 runs it" );
		WithDevice( ( device, reporter ) =>
		{
			device.Wait( device.Submit( device.BeginCommandList( QueueType.Graphics, "Before the fault" ) ) );

			// Long enough for the driver to say the device is lost itself (only then is there a fault report to read)
			device.HangSeconds = double.TryParse( Environment.GetEnvironmentVariable( "BOREALIS_GPU_REAL_FAULT_SECONDS" ), out var seconds ) ? seconds : 20;
			var point = device.ForceGpuFault();
			try { device.Wait( point ); }
			catch ( GpuException ) { }

			var start = System.Diagnostics.Stopwatch.GetTimestamp();
			while ( !device.IsLost && System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalSeconds < device.HangSeconds + 10 )
			{
				try { device.BeginFrame(); }
				catch ( GpuException ) { }
			}

			Assert.IsTrue( device.IsLost, "the forced fault didn't stop the GPU" );
			var report = device.ReportLoss();
			Console.WriteLine( report.Diagnostics );

			// The breadcrumbs name the faulting dispatch: its list reached, the work after the marker before it never done
			StringAssert.Matches( report.Diagnostics, new System.Text.RegularExpressions.Regex( @"REACHED   frame \d+  Forced GPU fault .*done to 'Faulting dispatch'" ) );
			StringAssert.Contains( report.Diagnostics, "Forced GPU fault: borealis_gpu_forced_fault.cs" );
			Assert.AreEqual( 1, reporter.Sent.Count );

			// A driver that loses the device for it (rather than stalling) says where it faulted
			if ( device.IsHung ) return;
			StringAssert.Contains( report.Diagnostics, "[device_faults]" );
			Assert.AreNotEqual( "unavailable", reporter.Tag( "gpu_crash_fault" ) );

			// The vendor's own fault data, when the driver gives it, is written for the vendor to decode
			if ( report.Diagnostics.Contains( "  Vendor binary: " ) ) StringAssert.Contains( report.Diagnostics, "written to " );
		}, markers: true, validation: false, bufferAddresses: true, dumps: true );
	}

	static void WithDevice( Action<Device, FakeReporter> test, bool markers = false, bool validation = true, bool bufferAddresses = false, string[] expectedErrors = null, bool dumps = false )
	{
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );

		using var reporter = new FakeReporter();
		var errors = new List<string>();
		Device device = null;
		try
		{
			try
			{
				device = Device.Create( new DeviceOptions
				{
					ApplicationName = "Borealis.Gpu.Test",
					Validation = validation,
					Presentation = false,
					ProgressMarkers = markers,
					BufferAddresses = bufferAddresses,
					CrashReporter = reporter,
					CrashDumpFolder = dumps ? System.IO.Path.Combine( System.IO.Path.GetTempPath(), "borealis-gpu-crash-dumps" ) : null,
					Message = m =>
					{
						if ( m.Severity == MessageSeverity.Error && m.Id != "Borealis.Gpu.DeviceLost" && !(expectedErrors?.Contains( m.Id ) ?? false) ) lock ( errors ) errors.Add( m.Text );
					},
				} );
			}
			catch ( GpuException e )
			{
				Missing.Gpu( e.Message );
			}

			if ( markers && !device.MarkerWords ) Assert.Inconclusive( "The device has no VK_AMD_buffer_marker" );
			test( device, reporter );
		}
		finally
		{
			device?.Dispose();
		}

		Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
	}
}
