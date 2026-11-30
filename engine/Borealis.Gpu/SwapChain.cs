using System.Threading;
using Borealis.Gpu.Vulkan;

namespace Borealis.Gpu;

/// <summary>
/// A swap chain to create (<see cref="Device.CreateSwapChain"/>).
/// </summary>
public struct SwapChainInfo
{
	/// <summary>The window it presents to.</summary>
	public SurfaceSource Surface;

	/// <summary>The size to start at; the surface's own size wins where it has one.</summary>
	public int Width, Height;

	/// <summary>How presentation is paced.</summary>
	public PresentMode PresentMode;

	/// <summary>Images to ask for; 0 for 3.</summary>
	public int ImageCount;

	/// <summary>
	/// Prefer a linear (UNORM) format, for applications that encode sRGB themselves. Off by default: images are sRGB, so
	/// linear output is encoded on write.
	/// </summary>
	public bool Linear;

	/// <summary>Require a surface and format that support blitting into the swapchain images.</summary>
	public bool RequireBlitDestination;
}

/// <summary>
/// A window's chain of images to present (<see cref="Device.CreateSwapChain"/>). Each frame: <see cref="Acquire"/> an image,
/// draw into it (moving it from <see cref="ImageLayout.Undefined"/> to <see cref="ImageLayout.ColorTarget"/>, and to
/// <see cref="ImageLayout.Present"/> at the end), <see cref="Device.Submit"/> naming this swap chain, then
/// <see cref="Present"/>. Belongs to the thread that drives frames.
/// </summary>
public sealed unsafe class SwapChain : IDisposable
{
	readonly Device device;
	readonly VkDeviceApi vk;
	readonly Device.PresentLane presentLane;
	SwapChainInfo info;
	ulong surface;

	ulong swapchain;
	TextureHandle[] images = [];
	ulong[] presentSemaphores = [];
	(ulong Handle, bool Pending)[] presentFences = [];
	SyncPoint lastDraw;
	readonly object acquireFenceLock = new();
	readonly List<AcquireSemaphore> acquireSemaphores = new();
	uint imageIndex;
	int acquireSlot = -1;

	// A semaphore an acquire signals: free again once the submission that waited for it is done (WaitedBy), or if no
	// acquire used it yet; Pending while an acquire signalled it and nothing waited for it yet
	sealed class AcquireSemaphore
	{
		public ulong Handle;
		public SyncPoint WaitedBy;
		public bool Pending;

		// Signalled with the semaphore, when the window system gives the image back (Armed until it's reset for another
		// acquire): what the hang watch reads to tell an image never given back from a GPU that stopped (DescribeAcquires)
		public ulong Fence;
		public bool Armed;
		public long AcquiredTicks;
		public uint Image;
	}
	bool outOfDate;
	bool surfaceLost;
	bool disposed;

	/// <summary>The images' format.</summary>
	public Format Format { get; private set; }

	/// <summary>The images' size.</summary>
	public int Width { get; private set; }

	/// <summary>The images' size.</summary>
	public int Height { get; private set; }

	/// <summary>The pacing in use, after falling back from what was asked for.</summary>
	public PresentMode PresentMode { get; private set; }

	/// <summary>How many images it has.</summary>
	public int ImageCount => images.Length;

	/// <summary>The image <see cref="Acquire"/> returned, until it's presented.</summary>
	public TextureHandle Current { get; private set; }

	internal bool HasImage => Current.IsValid;

	/// <summary>
	/// Submissions naming this swap chain since its image was acquired (<see cref="Device.Submit"/>): the first waits for the
	/// acquire and signals the present; a present must follow exactly one.
	/// </summary>
	internal int SubmitsForImage;

	/// <summary>
	/// Images presented with no submission for them since they were acquired (a frame whose last block never submitted),
	/// and submissions naming the swap chain again for the same image. Each would leave the queue waiting on a semaphore
	/// nothing signals, which the GPU's watchdog takes as a hang and resets the device for: <see cref="Present"/> and
	/// <see cref="Device.Submit"/> now cover both, and count them here.
	/// </summary>
	public int PresentsWithoutSubmit { get; private set; }

	/// <inheritdoc cref="PresentsWithoutSubmit"/>
	public int RepeatedSubmits { get; internal set; }
	internal Device Owner => device;
	internal ulong AcquireSemaphoreHandle => acquireSemaphores[acquireSlot].Handle;

	/// <summary>Acquire semaphores made so far, for the tests: one more each time every one was still in use.</summary>
	internal int AcquireSemaphoreCount => acquireSemaphores.Count;

	/// <summary>
	/// The submission naming this swap chain (<see cref="Device.Submit"/>) waits for the acquire's semaphore: it's free for
	/// another acquire once <paramref name="point"/> is done.
	/// </summary>
	internal void AcquireWaited( SyncPoint point )
	{
		var semaphore = acquireSemaphores[acquireSlot];
		lock ( acquireFenceLock )
		{
			semaphore.WaitedBy = point;
			semaphore.Pending = false;
			lastDraw = point;
		}
	}

	// A semaphore no acquire signalled that nothing waits for yet, else a new one. Acquires aren't tied to frames: one per
	// device frame or several in a frame (a window presenting its last frame again while the game is busy, a resize) alike
	int FreeAcquireSemaphore()
	{
		for ( int i = 0; i < acquireSemaphores.Count; i++ )
		{
			var semaphore = acquireSemaphores[i];
			if ( !semaphore.Pending && (!semaphore.WaitedBy.IsValid || device.IsComplete( semaphore.WaitedBy )) ) return i;
		}

		var fresh = NewAcquireSemaphore();
		lock ( acquireFenceLock ) acquireSemaphores.Add( fresh );
		return acquireSemaphores.Count - 1;
	}
	internal ulong PresentSemaphore => presentSemaphores[imageIndex];

	internal SwapChain( Device device, in SwapChainInfo info )
	{
		if ( !device.Presentation ) throw new GpuException( "This device was made without presentation (DeviceOptions.Presentation)" );

		this.device = device;
		this.info = info;
		vk = device.Vk;
		OpenSurface();
		try
		{
			for ( int i = 0; i < device.FramesInFlight; i++ ) acquireSemaphores.Add( NewAcquireSemaphore() );
			Create( info.Width, info.Height );
		}
		catch
		{
			// What was made before the failure: a window that can't be presented to yet is tried again
			foreach ( var semaphore in acquireSemaphores ) DestroyAcquireSemaphore( semaphore );
			acquireSemaphores.Clear();
			CloseSurface();
			throw;
		}

		presentLane = device.AcquirePresentLane();
		device.Register( this );
	}

	void OpenSurface()
	{
		var created = info.Surface.CreateSurface( device.Instance );
		try
		{
			var queue = device.QueueFor( QueueType.Graphics );
			uint supported;
			device.Instance.vkGetPhysicalDeviceSurfaceSupportKHR( device.PhysicalDevice, queue.Family, created, &supported ).Check( "vkGetPhysicalDeviceSurfaceSupportKHR" );
			if ( supported == 0 ) throw new GpuException( "The graphics queue can't present to this window" );
			surface = created;
		}
		catch
		{
			device.Instance.vkDestroySurfaceKHR( device.Instance.Instance, created, null );
			throw;
		}
	}

	void CloseSurface()
	{
		if ( surface != 0 ) device.Instance.vkDestroySurfaceKHR( device.Instance.Instance, surface, null );
		surface = 0;
	}

	AcquireSemaphore NewAcquireSemaphore()
	{
		var slot = new AcquireSemaphore();
		slot.Handle = CreateSemaphore();
		try { slot.Fence = CreateFence(); }
		catch
		{
			vk.vkDestroySemaphore( vk.Device, slot.Handle, null );
			throw;
		}
		return slot;
	}

	ulong CreateFence()
	{
		var create = new VkFenceCreateInfo { sType = VkStructureType.FenceCreateInfo };
		ulong fence;
		vk.vkCreateFence( vk.Device, &create, null, &fence ).Check( "vkCreateFence" );
		return fence;
	}

	void DestroyAcquireSemaphore( AcquireSemaphore semaphore )
	{
		vk.vkDestroySemaphore( vk.Device, semaphore.Handle, null );
		vk.vkDestroyFence( vk.Device, semaphore.Fence, null );
	}

	ulong CreateSemaphore()
	{
		var create = new VkSemaphoreCreateInfo { sType = VkStructureType.SemaphoreCreateInfo };
		ulong semaphore;
		vk.vkCreateSemaphore( vk.Device, &create, null, &semaphore ).Check( "vkCreateSemaphore" );
		return semaphore;
	}

	void Create( int width, int height )
	{
		var instance = device.Instance;
		VkSurfaceCapabilitiesKHR caps;
		instance.vkGetPhysicalDeviceSurfaceCapabilitiesKHR( device.PhysicalDevice, surface, &caps ).Check( "vkGetPhysicalDeviceSurfaceCapabilitiesKHR" );

		// A surface with a size of its own (Win32, X11) dictates it; Wayland leaves it to us
		uint w, h;
		if ( caps.currentExtent.width != uint.MaxValue )
		{
			w = caps.currentExtent.width;
			h = caps.currentExtent.height;
		}
		else
		{
			w = (uint)Math.Clamp( width, (int)caps.minImageExtent.width, (int)caps.maxImageExtent.width );
			h = (uint)Math.Clamp( height, (int)caps.minImageExtent.height, (int)caps.maxImageExtent.height );
		}

		Width = (int)w;
		Height = (int)h;
		if ( w == 0 || h == 0 ) return; // Minimised: nothing to make until it's restored

		uint formatCount;
		instance.vkGetPhysicalDeviceSurfaceFormatsKHR( device.PhysicalDevice, surface, &formatCount, null ).Check( "vkGetPhysicalDeviceSurfaceFormatsKHR" );
		var formats = stackalloc VkSurfaceFormatKHR[(int)formatCount];
		instance.vkGetPhysicalDeviceSurfaceFormatsKHR( device.PhysicalDevice, surface, &formatCount, formats ).Check( "vkGetPhysicalDeviceSurfaceFormatsKHR" );
		if ( formatCount == 0 ) throw new GpuException( "The window surface exposes no swapchain image formats" );

		var chosen = formats[0];
		ReadOnlySpan<VkFormat> preferred = info.Linear ? [VkFormat.B8G8R8A8Unorm, VkFormat.R8G8B8A8Unorm] : [VkFormat.B8G8R8A8Srgb, VkFormat.R8G8B8A8Srgb];
		var found = false;
		foreach ( var want in preferred )
		{
			for ( int i = 0; i < formatCount && !found; i++ )
			{
				if ( formats[i].format == want && formats[i].colorSpace == Vulkan.Vk.ColorSpaceSrgbNonlinear )
				{
					chosen = formats[i];
					found = true;
				}
			}
		}
		if ( formatCount == 1 && chosen.format == VkFormat.Undefined ) chosen.format = preferred[0];

		if ( info.RequireBlitDestination )
		{
			if ( (caps.supportedUsageFlags & Vulkan.Vk.ImageTransferDst) == 0 )
				throw new GpuException( "The window surface does not support transfer destinations for swapchain images" );
			if ( !SupportsBlitDestination( chosen.format ) )
			{
				found = false;
				for ( int i = 0; i < formatCount; i++ )
				{
					if ( formats[i].colorSpace != chosen.colorSpace || !SupportsBlitDestination( formats[i].format ) ) continue;
					chosen = formats[i];
					found = true;
					break;
				}
				if ( !found ) throw new GpuException( "The window surface has no swapchain format that accepts blits" );
			}
		}

		uint modeCount;
		instance.vkGetPhysicalDeviceSurfacePresentModesKHR( device.PhysicalDevice, surface, &modeCount, null ).Check( "vkGetPhysicalDeviceSurfacePresentModesKHR" );
		var modes = stackalloc VkPresentMode[(int)modeCount];
		instance.vkGetPhysicalDeviceSurfacePresentModesKHR( device.PhysicalDevice, surface, &modeCount, modes ).Check( "vkGetPhysicalDeviceSurfacePresentModesKHR" );

		var modeTotal = (int)modeCount;
		bool Has( VkPresentMode mode )
		{
			for ( int i = 0; i < modeTotal; i++ )
			{
				if ( modes[i] == mode ) return true;
			}

			return false;
		}

		var presentMode = VkPresentMode.Fifo;
		PresentMode = PresentMode.Fifo;
		if ( info.PresentMode == PresentMode.FifoLatestReady && device.FifoLatestReady && Has( VkPresentMode.FifoLatestReady ) ) (presentMode, PresentMode) = (VkPresentMode.FifoLatestReady, PresentMode.FifoLatestReady);
		else if ( info.PresentMode == PresentMode.FifoLatestReady && !Has( VkPresentMode.Mailbox ) && Has( VkPresentMode.Immediate ) ) (presentMode, PresentMode) = (VkPresentMode.Immediate, PresentMode.Immediate);
		else if ( info.PresentMode == PresentMode.Immediate && Has( VkPresentMode.Immediate ) ) (presentMode, PresentMode) = (VkPresentMode.Immediate, PresentMode.Immediate);
		else if ( info.PresentMode != PresentMode.Fifo && Has( VkPresentMode.Mailbox ) ) (presentMode, PresentMode) = (VkPresentMode.Mailbox, PresentMode.Mailbox);

		var count = (uint)(info.ImageCount > 0 ? info.ImageCount : 3);
		count = Math.Max( count, caps.minImageCount );
		if ( caps.maxImageCount != 0 ) count = Math.Min( count, caps.maxImageCount );

		var usage = Vulkan.Vk.ImageColorAttachment | (caps.supportedUsageFlags & (Vulkan.Vk.ImageTransferDst | Vulkan.Vk.ImageTransferSrc));
		var old = swapchain;
		var create = new VkSwapchainCreateInfoKHR
		{
			sType = VkStructureType.SwapchainCreateInfoKhr,
			surface = surface,
			minImageCount = count,
			imageFormat = chosen.format,
			imageColorSpace = chosen.colorSpace,
			imageExtent = new VkExtent2D { width = w, height = h },
			imageArrayLayers = 1,
			imageUsage = usage,
			preTransform = (caps.supportedTransforms & Vulkan.Vk.TransformIdentity) != 0 ? Vulkan.Vk.TransformIdentity : caps.currentTransform,
			compositeAlpha = (caps.supportedCompositeAlpha & Vulkan.Vk.CompositeAlphaOpaque) != 0 ? Vulkan.Vk.CompositeAlphaOpaque : caps.supportedCompositeAlpha & (uint)-(int)caps.supportedCompositeAlpha,
			presentMode = presentMode,
			clipped = 1,
			oldSwapchain = old,
		};

		// Passing oldSwapchain retires it even if creation fails. A retry must not pass it again.
		ulong created;
		VkResult result;
		using ( device.InCall( "vkCreateSwapchainKHR"u8 ) )
			result = vk.vkCreateSwapchainKHR( vk.Device, &create, null, &created );
		swapchain = 0;
		if ( old != 0 ) vk.vkDestroySwapchainKHR( vk.Device, old, null );
		device.Check( result, "vkCreateSwapchainKHR" );
		swapchain = created;

		// For device-loss reports: a remade chain starts its images again from the first
		device.RememberEvent( "swap chain made, width:", w );

		try
		{
			TakeImages( w, h, chosen.format, usage );
		}
		catch
		{
			// Undone in reverse, the chain last: there's none until the next acquire or resize makes one again
			for ( int i = images.Length - 1; i >= 0; i-- )
			{
				if ( i < presentFences.Length && presentFences[i].Handle != 0 ) vk.vkDestroyFence( vk.Device, presentFences[i].Handle, null );
				if ( presentSemaphores[i] != 0 ) vk.vkDestroySemaphore( vk.Device, presentSemaphores[i], null );
				if ( images[i].IsValid ) device.RemoveExternalTexture( images[i] );
			}

			images = [];
			presentSemaphores = [];
			presentFences = [];
			vk.vkDestroySwapchainKHR( vk.Device, swapchain, null );
			swapchain = 0;
			throw;
		}

		outOfDate = false;
	}

	/// <summary>Called once each swap chain image is registered with the device, by index: for the tests to make one fail.</summary>
	internal static Action<int> ImageTakenForTests { get; set; }
	bool SupportsBlitDestination( VkFormat format )
	{
		if ( format == VkFormat.Undefined ) return false;
		VkFormatProperties properties;
		device.Instance.vkGetPhysicalDeviceFormatProperties( device.PhysicalDevice, format, &properties );
		return (properties.optimalTilingFeatures & Vulkan.Vk.FormatFeatureBlitDst) != 0;
	}

	/// <summary>The new chain's images, each registered with the device as a texture, and a present semaphore for each.</summary>
	void TakeImages( uint w, uint h, VkFormat format, uint usage )
	{
		images = [];
		presentSemaphores = [];
		uint imageCount;
		vk.vkGetSwapchainImagesKHR( vk.Device, swapchain, &imageCount, null ).Check( "vkGetSwapchainImagesKHR" );
		var vkImages = stackalloc ulong[(int)imageCount];
		vk.vkGetSwapchainImagesKHR( vk.Device, swapchain, &imageCount, vkImages ).Check( "vkGetSwapchainImagesKHR" );

		Format = Formats.FromVk( format );
		var textureInfo = new TextureInfo
		{
			Width = (int)w,
			Height = (int)h,
			Depth = 1,
			Layers = 1,
			Mips = 1,
			Samples = 1,
			Format = Format,
			Usage = TextureUsage.ColorTarget
				| ((usage & Vulkan.Vk.ImageTransferDst) != 0 ? TextureUsage.CopyDestination : 0)
				| ((usage & Vulkan.Vk.ImageTransferSrc) != 0 ? TextureUsage.CopySource : 0),
			Name = "Swap chain",
		};

		images = new TextureHandle[imageCount];
		presentSemaphores = new ulong[imageCount];
		if ( device.PresentFences ) presentFences = new (ulong, bool)[imageCount];
		for ( int i = 0; i < imageCount; i++ )
		{
			images[i] = device.AddExternalTexture( vkImages[i], textureInfo, format );
			presentSemaphores[i] = CreateSemaphore();
			if ( presentFences.Length != 0 ) presentFences[i].Handle = CreateFence();
			device.SetName( VkObjectType.Image, vkImages[i], $"Swap chain image {i}" );
			ImageTakenForTests?.Invoke( i );
		}
	}

	void WaitForRetirement()
	{
		if ( device.LossAllowsRetirement( "retiring a swap chain" ) || swapchain == 0 ) return;
		if ( !device.PresentFences )
		{
			// Without a WSI completion fence, retain the legacy device-idle fallback.
			device.WaitIdle();
			return;
		}

		if ( lastDraw.IsValid ) device.WaitFor( lastDraw, QueueWaitReason.Drain );
		if ( device.LossAllowsRetirement( "retiring a swap chain" ) ) return;
		foreach ( var (handle, pending) in presentFences )
		{
			if ( pending ) WaitForFence( handle, "presentation to retire" );
		}
	}

	void Release()
	{
		// A successful acquire may still be signalling its fence and semaphore even when every queue is idle.
		if ( Current.IsValid && acquireSlot >= 0 && acquireSemaphores[acquireSlot] is { Pending: true } slot )
		{
			if ( !device.LossAllowsRetirement( "retiring an acquired image" ) )
			{
				try { WaitForImage( slot ); }
				catch ( GpuException e ) when ( e.IsDeviceLost && !device.IsHung ) { }
			}
			lock ( acquireFenceLock )
			{
				acquireSemaphores.RemoveAt( acquireSlot );
				DestroyAcquireSemaphore( slot );
			}
		}

		foreach ( var image in images ) device.RemoveExternalTexture( image );
		foreach ( var semaphore in presentSemaphores ) vk.vkDestroySemaphore( vk.Device, semaphore, null );
		foreach ( var (handle, _) in presentFences ) vk.vkDestroyFence( vk.Device, handle, null );
		presentFences = [];
		lastDraw = default;
		images = [];
		presentSemaphores = [];
		Current = default;
		acquireSlot = -1;
		unqueuedImage = -1;
	}

	/// <summary>
	/// Make the images a new size: after the window resizes. Waits for the GPU.
	/// </summary>
	public void Resize( int width, int height )
	{
		device.ThrowIfLost( "Resize" );
		FinishPresent();
		if ( !surfaceLost && images.Length == 0 && surface != 0 )
		{
			VkSurfaceCapabilitiesKHR caps;
			var result = device.Instance.vkGetPhysicalDeviceSurfaceCapabilitiesKHR( device.PhysicalDevice, surface, &caps );
			if ( result == VkResult.Success && (caps.currentExtent.width == 0 || caps.currentExtent.height == 0) )
			{
				Width = (int)caps.currentExtent.width;
				Height = (int)caps.currentExtent.height;
				return;
			}
			if ( result == VkResult.ErrorSurfaceLost ) surfaceLost = true;
		}
		if ( !surfaceLost && !outOfDate && unqueuedImage < 0 && images.Length != 0 && Width == width && Height == height ) return;
		WaitForRetirement();
		device.ThrowIfLost( "Resize" );
		Release();
		if ( surfaceLost )
		{
			if ( swapchain != 0 ) vk.vkDestroySwapchainKHR( vk.Device, swapchain, null );
			swapchain = 0;
			CloseSurface();
		}

		try
		{
			if ( surface == 0 ) OpenSurface();
			surfaceLost = false;
			Create( width, height );
		}
		catch ( GpuException e ) when ( e.Result == (int)VkResult.ErrorSurfaceLost )
		{
			surfaceLost = true;
		}
	}

	/// <summary>
	/// Pace presentation differently from now on (vsync switched): makes the images again with the new mode. Waits for the
	/// GPU. Not while an image is acquired.
	/// </summary>
	public void SetPresentMode( PresentMode mode )
	{
		if ( Current.IsValid ) throw new InvalidOperationException( "An image is acquired" );
		if ( info.PresentMode == mode ) return;
		info.PresentMode = mode;
		outOfDate = true;
		Resize( Width, Height );
	}

	/// <summary>
	/// Take the next image to draw into. Returns false, with no image, while the window is minimised. Recreates the
	/// images first if the window changed size.
	/// </summary>
	public bool Acquire( out TextureHandle image )
	{
		image = default;
		if ( Current.IsValid ) throw new InvalidOperationException( "The last acquired image wasn't presented" );

		// The swap chain is the present thread's until the last present is queued
		FinishPresent();

		for ( int attempt = 0; attempt < 2; attempt++ )
		{
			if ( surfaceLost || outOfDate || unqueuedImage >= 0 || swapchain == 0 || images.Length == 0 ) Resize( Width, Height );
			if ( images.Length == 0 ) return false;

			device.ThrowIfLost( "vkAcquireNextImageKHR" );
			acquireSlot = FreeAcquireSemaphore();
			var slot = acquireSemaphores[acquireSlot];
			if ( slot.Armed )
			{
				// Signalled already (what waited for its semaphore is done): seen so before it's reset
				WaitForImage( slot );
				var fence = slot.Fence;
				VkResult reset;
				lock ( acquireFenceLock )
				{
					reset = vk.vkResetFences( vk.Device, 1, &fence );
					if ( reset == VkResult.Success ) slot.Armed = false;
				}
				device.Check( reset, "vkResetFences" );
			}

			uint index;
			var result = AcquireNext( &index );

			if ( result == VkResult.ErrorOutOfDate )
			{
				outOfDate = true;
				continue;
			}

			if ( result == VkResult.ErrorSurfaceLost )
			{
				surfaceLost = true;
				continue;
			}

			if ( result == VkResult.Suboptimal ) outOfDate = true;
			else device.Check( result, "vkAcquireNextImageKHR" );

			lock ( acquireFenceLock )
			{
				slot.Pending = true;
				slot.Armed = true;
				slot.Image = index;
				slot.AcquiredTicks = System.Diagnostics.Stopwatch.GetTimestamp();
			}
			imageIndex = index;
			Current = image = images[index];
			SubmitsForImage = 0;
			device.RememberEvent( "acquired image, slot*16+image:", acquireSlot * 16 + index );
			return true;
		}

		return false;
	}

	/// <summary>
	/// Queue the acquired image for presentation after its submission finishes. If nothing was submitted, present a clear image.
	/// </summary>
	public void Present()
	{
		if ( !Current.IsValid ) throw new InvalidOperationException( "No image was acquired" );
		device.ThrowIfLost( "vkQueuePresentKHR" );

		// Nothing was submitted for the image: consume the acquire semaphore and signal the present semaphore by clearing it.
		if ( SubmitsForImage == 0 )
		{
			PresentsWithoutSubmit++;
			device.RememberEvent( "present without a submission for the image:", (int)imageIndex );
			device.Warn( "Borealis.Gpu.PresentWithoutSubmit", "A swap chain image was presented with nothing submitted for it since it was acquired; it was cleared before presentation" + (PresentsWithoutSubmit == 1 ? " (first time, from:\n" + Environment.StackTrace + ")" : "") );
			var list = device.BeginCommandList( QueueType.Graphics, "Present without a frame" );
			try
			{
				list.Barrier( TextureBarrier.Transition( Current, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.ColorTargetOutput, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
				list.BeginRendering( [ColorTarget.Of( Current, new System.Numerics.Vector4( 0, 0, 0, 1 ) )] );
				list.EndRendering();
				list.Barrier( TextureBarrier.Transition( Current, ImageLayout.ColorTarget, ImageLayout.Present, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite, PipelineStage.BottomOfPipe, MemoryAccess.None ) );
			}
			catch
			{
				list.Discard();
				throw;
			}
			device.Submit( list, default, this );
		}

		// The submission the present waits for: the frame's own, or the empty one above
		var drawn = acquireSemaphores[acquireSlot].WaitedBy;
		device.ThrowIfLost( "vkQueuePresentKHR" );
		if ( PresentOnThread )
		{
			PresentLater( imageIndex, drawn );
			Current = default;
			return;
		}

		bool enqueued = false;
		try { PresentNow( imageIndex, drawn, out enqueued ); }
		finally
		{
			if ( enqueued ) Current = default;
		}
	}

	/// <summary>
	/// Queue the presents on a thread of their own (<see cref="Present"/> hands the image over and returns): the present
	/// call's own cost leaves the thread driving frames. The next <see cref="Acquire"/>, a resize and disposing wait for the
	/// last present to be queued, and an error it met (a lost device) is thrown there.
	/// </summary>
	public bool PresentOnThread { get; set; }

	System.Threading.Thread presentThread;

	/// <summary>
	/// Whether the present thread hasn't queued the last present handed to it yet: an <see cref="Acquire"/> now waits for it.
	/// </summary>
	public bool Presenting
	{
		get
		{
			if ( presentThread is null ) return false;
			lock ( presentGate ) return presentWaiting >= 0;
		}
	}

	/// <summary>Whether the present thread is running, for the tests.</summary>
	internal bool PresentThreadRunning => presentThread is { IsAlive: true };

	readonly object presentGate = new();
	int presentWaiting = -1;
	SyncPoint presentDrawn;
	bool presentStopping;
	Exception presentError;
	int unqueuedImage = -1;

	void PresentLater( uint index, SyncPoint drawn )
	{
		lock ( presentGate )
		{
			while ( presentWaiting >= 0 ) System.Threading.Monitor.Wait( presentGate );
			if ( presentThread is null )
			{
				presentStopping = false;
				var thread = new System.Threading.Thread( PresentLoop ) { IsBackground = true, Name = "Borealis.Gpu present", Priority = System.Threading.ThreadPriority.AboveNormal };
				thread.Start();
				presentThread = thread;
			}
			presentWaiting = (int)index;
			presentDrawn = drawn;
			System.Threading.Monitor.PulseAll( presentGate );
		}
	}

	void PresentLoop()
	{
		while ( true )
		{
			int index;
			SyncPoint drawn;
			lock ( presentGate )
			{
				while ( presentWaiting < 0 && !presentStopping ) System.Threading.Monitor.Wait( presentGate );
				if ( presentWaiting < 0 ) return;
				index = presentWaiting;
				drawn = presentDrawn;
			}

			Exception failed = null;
			bool enqueued = false;
			try
			{
				PresentNow( (uint)index, drawn, out enqueued );
			}
			catch ( Exception e )
			{
				failed = e;
			}

			lock ( presentGate )
			{
				// The first failure is the one thrown: a later one is most often what the first left behind
				presentError ??= failed;
				// Rejected before enqueue: the image and its semaphore still belong to this chain.
				if ( !enqueued ) unqueuedImage = index;
				presentWaiting = -1;
				System.Threading.Monitor.PulseAll( presentGate );
			}
		}
	}

	/// <summary>Wait until the last present handed to the present thread is queued; throw what it met.</summary>
	void FinishPresent()
	{
		if ( presentThread is null ) return;
		Exception error;
		lock ( presentGate )
		{
			while ( presentWaiting >= 0 ) System.Threading.Monitor.Wait( presentGate );
			error = presentError;
			presentError = null;
		}

		if ( error is not null ) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw( error );
	}

	/// <summary>
	/// Wait for drawing on the CPU before enqueueing each present. Opt in on a window system known to poll for rendering
	/// in the driver (for example X11 without DRI3); compositor and GPU completion timing cannot identify that reliably.
	/// <c>BOREALIS_PRESENT_WAIT=1</c> enables it by default.
	/// </summary>
	public bool WaitsForDrawing { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_PRESENT_WAIT" ) == "1";

	long presentLockWaitTicks;

	/// <summary>Stopwatch ticks spent acquiring the native presentation queue lock, excluding time in the driver.</summary>
	public long PresentLockWaitTicks => Interlocked.Read( ref presentLockWaitTicks );

	void PresentNow( uint imageIndex, SyncPoint drawn, out bool enqueued )
	{
		enqueued = false;
		if ( WaitsForDrawing && drawn.IsValid ) device.WaitFor( drawn, QueueWaitReason.Present );
		var fence = 0ul;
		if ( presentFences.Length != 0 )
		{
			ref var entry = ref presentFences[imageIndex];
			fence = entry.Handle;
			if ( entry.Pending )
			{
				WaitForFence( fence, "presentation to retire" );
				device.Check( vk.vkResetFences( vk.Device, 1, &fence ), "vkResetFences (present)" );
				entry.Pending = false;
			}
		}

		var semaphore = presentSemaphores[imageIndex];
		var chain = swapchain;
		var index = imageIndex;
		var fenceInfo = new VkSwapchainPresentFenceInfo { sType = VkStructureType.SwapchainPresentFenceInfo, swapchainCount = 1, pFences = &fence };
		var present = new VkPresentInfoKHR
		{
			sType = VkStructureType.PresentInfoKhr,
			pNext = fence != 0 ? &fenceInfo : null,
			waitSemaphoreCount = 1,
			pWaitSemaphores = &semaphore,
			swapchainCount = 1,
			pSwapchains = &chain,
			pImageIndices = &index,
		};

		VkResult result;
		long presentStart, presentEnd;
		var lockStart = System.Diagnostics.Stopwatch.GetTimestamp();
		using ( device.InCall( "vkQueuePresentKHR"u8 ) )
			lock ( presentLane.Gate )
			{
				Interlocked.Add( ref presentLockWaitTicks, System.Diagnostics.Stopwatch.GetTimestamp() - lockStart );
				device.ThrowIfLost( "vkQueuePresentKHR" );
				presentStart = System.Diagnostics.Stopwatch.GetTimestamp();
				result = vk.vkQueuePresentKHR( presentLane.Handle, &present );
				presentEnd = System.Diagnostics.Stopwatch.GetTimestamp();
			}
		enqueued = result is VkResult.Success or VkResult.Suboptimal or VkResult.ErrorOutOfDate or VkResult.ErrorSurfaceLost;
		if ( fence != 0 && enqueued ) presentFences[imageIndex].Pending = true;
		if ( Memory.AllocationTrace.Enabled ) Memory.AllocationTrace.Note( false, 0, -1, Memory.AllocationTrace.Present, 0, presentStart, presentEnd - presentStart );

		device.RememberEvent( "presented image, result*16+image:", (int)result * 16 + index );
		if ( result is VkResult.ErrorOutOfDate or VkResult.Suboptimal ) outOfDate = true;
		else if ( result == VkResult.ErrorSurfaceLost ) surfaceLost = true;
		else device.Check( result, "vkQueuePresentKHR" );
	}

	/// <summary>
	/// <c>vkAcquireNextImageKHR</c> in slices rather than with no timeout: an image that never comes back (the GPU stopped)
	/// takes the device as lost after <see cref="Device.HangSeconds"/> instead of holding the thread forever.
	/// </summary>
	VkResult AcquireNext( uint* index )
	{
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		using var _ = device.Enter( "vkAcquireNextImageKHR" );
		while ( true )
		{
			VkResult result;
			using ( device.InCall( "vkAcquireNextImageKHR"u8 ) ) result = vk.vkAcquireNextImageKHR( vk.Device, swapchain, 500_000_000, acquireSemaphores[acquireSlot].Handle, acquireSemaphores[acquireSlot].Fence, index );
			if ( result is not (VkResult.Timeout or VkResult.NotReady) ) return result;

			var waited = System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalSeconds;
			if ( waited >= device.HangSeconds )
			{
				device.MarkLost( $"No swap chain image came back in {waited:F0} s", call: "host_timeout", result: $"no image in {waited:F0} s (vkAcquireNextImageKHR)" );
				device.ThrowIfLost( "vkAcquireNextImageKHR" );
			}
		}
	}

	/// <summary>
	/// Whether the submission for an acquired image (<see cref="Device.Submit"/>) first waits on the CPU until the window
	/// system has given the image back, so the GPU never waits for it. An acquire on Windows returns an image the window
	/// system may still hold; a queue left waiting for it on the GPU while the window system stopped composing for a few
	/// seconds (after a game's close, beside other GPU work) was where a GPU timeout reset the whole machine, and the image
	/// still hadn't come back. Waiting on the CPU stalls only this frame. On by default on Windows;
	/// <c>BOREALIS_ACQUIRE_WAIT</c> 1 or 0 overrides.
	/// </summary>
	public bool WaitsForImages { get; set; } = WaitsForImagesDefault;

	/// <summary>The default of <see cref="WaitsForImages"/>.</summary>
	public static bool WaitsForImagesDefault { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_ACQUIRE_WAIT" ) switch
	{
		"1" => true,
		"0" => false,
		_ => OperatingSystem.IsWindows(),
	};

	/// <summary>Wait on the CPU until the acquired image is given back (<see cref="WaitsForImages"/>).</summary>
	internal void WaitForAcquired()
	{
		if ( Current.IsValid && acquireSlot >= 0 && acquireSemaphores[acquireSlot] is { Armed: true } slot ) WaitForImage( slot );
	}

	/// <summary>
	/// Wait in slices for an acquired image's fence: taken as lost after <see cref="Device.HangSeconds"/>, as an image that
	/// never comes back.
	/// </summary>
	void WaitForImage( AcquireSemaphore slot ) => WaitForFence( slot.Fence, "an acquired image to be given back" );

	void WaitForFence( ulong fence, string operation )
	{
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		while ( true )
		{
			device.ThrowIfLost( "vkWaitForFences" );
			var result = vk.vkWaitForFences( vk.Device, 1, &fence, 1, 100_000_000 );
			if ( result == VkResult.Success ) return;
			if ( result != VkResult.Timeout )
			{
				device.Check( result, "vkWaitForFences" );
				return;
			}

			var waited = System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalSeconds;
			if ( waited >= device.HangSeconds )
			{
				device.MarkLost( $"Waited {waited:F0} s for {operation}", call: "host_timeout", result: "vkWaitForFences timed out" );
				device.ThrowIfLost( "vkWaitForFences" );
			}
		}
	}

	/// <summary>
	/// For the hang watch: each acquired image the GPU hasn't finished waiting for, and whether the window system has given
	/// it back. The fence cannot be reset or freed while being inspected.
	/// </summary>
	internal string DescribeAcquires()
	{
		if ( !Monitor.TryEnter( acquireFenceLock ) ) return "";
		try
		{
			var text = new System.Text.StringBuilder();
			foreach ( var slot in acquireSemaphores )
			{
				if ( !slot.Armed || !slot.Pending && device.QueueFor( slot.WaitedBy.Queue ).CompletedSeen >= slot.WaitedBy.Value ) continue;
				var status = vk.vkGetFenceStatus( vk.Device, slot.Fence );
				var given = status == VkResult.Success ? "given back" : status == VkResult.NotReady ? "NOT given back" : status.ToString();
				var waiting = slot.Pending ? "not submitted for yet" : $"waited for by {slot.WaitedBy.Queue} {slot.WaitedBy.Value}";
				text.Append( $"; image {slot.Image} acquired {System.Diagnostics.Stopwatch.GetElapsedTime( slot.AcquiredTicks ).TotalMilliseconds:F0} ms ago, {given}, {waiting}" );
			}

			return text.ToString();
		}
		finally { Monitor.Exit( acquireFenceLock ); }
	}

	/// <summary>
	/// Wait for the GPU and destroy the swap chain and its surface.
	/// </summary>
	public void Dispose()
	{
		if ( disposed ) return;

		// The present thread stops once its last present is queued; what it met no longer matters
		if ( presentThread is not null )
		{
			lock ( presentGate )
			{
				while ( presentWaiting >= 0 ) System.Threading.Monitor.Wait( presentGate );
				presentStopping = true;
				System.Threading.Monitor.PulseAll( presentGate );
			}

			presentThread.Join();
			presentThread = null;
		}

		try { WaitForRetirement(); }
		catch ( GpuException e ) when ( e.IsDeviceLost && !device.IsHung ) { }
		Release();
		device.Unregister( this );
		lock ( acquireFenceLock )
		{
			foreach ( var semaphore in acquireSemaphores ) DestroyAcquireSemaphore( semaphore );
			acquireSemaphores.Clear();
		}
		if ( swapchain != 0 ) vk.vkDestroySwapchainKHR( vk.Device, swapchain, null );
		CloseSurface();
		device.ReleasePresentLane( presentLane );
		disposed = true;
	}
}

public sealed partial class Device
{
	/// <summary>
	/// Create a swap chain for a window. The device must have been made with <see cref="DeviceOptions.Presentation"/>.
	/// </summary>
	public SwapChain CreateSwapChain( in SwapChainInfo info ) => new( this, info );
}
