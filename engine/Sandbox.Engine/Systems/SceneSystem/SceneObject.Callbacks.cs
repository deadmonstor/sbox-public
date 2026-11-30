namespace Sandbox;

public partial class SceneObject
{
	internal interface SceneObjectCallbacks : IValid
	{
		Rendering.CommandList ExecuteBefore { get; }
		Rendering.CommandList ExecuteAfter { get; }
	}

	internal SceneObjectCallbacks CallbackTarget;
}
