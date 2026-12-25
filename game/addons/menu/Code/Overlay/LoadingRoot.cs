using MenuProject;
using MenuProject.Overlay.Overlays;
using Sandbox;

/// <summary>
/// The loading screen's own root, rather than a child of <see cref="MenuOverlay"/>. The overlay sizes
/// things by desktop scale; a plain root panel sizes them by screen height (1080 tall is 1:1, the same
/// as a ScreenPanel's ConsistentHeight) like the main menu does - and coming out of the menu, that's
/// how the loading screen should look. Made straight after the overlay so it draws over it.
/// </summary>
public sealed class LoadingRoot : RootPanel
{
	public static LoadingRoot Instance;

	LoadingOverlay _overlay;
	RealTimeSince _sinceVisible;

	public LoadingRoot()
	{
		// Only the loading screen itself takes the mouse, and only while it's up
		Style.PointerEvents = PointerEvents.None;
		Style.ZIndex = 1000;
	}

	// The root keeps its place between the menu and the platform. The screen itself is only
	// needed while loading and through its 0.35s fade.
	internal void UpdateVisibility()
	{
		if ( LoadingView.IsVisible )
		{
			_sinceVisible = 0;
			_overlay ??= AddChild<LoadingOverlay>();
		}
		else if ( _overlay is not null && _sinceVisible > 1 )
		{
			_overlay.Delete( true );
			_overlay = null;
		}
	}
}
