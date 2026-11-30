namespace Borealis;

/// <summary>
/// Computes next frame's fog from depth, lights and shadows, after all other layers
/// (<c>CRenderingPipelineStandard::AddLayersToView</c>).
/// </summary>
internal sealed class VolumetricFogLayer : RenderLayer
{
	public VolumetricFogLayer() : base( "VolumetricFog" ) { }

	public override bool IsNeeded( RenderFrame frame ) => frame.System.Fog.Active;

	// The froxels are culled and lit against scene depth
	public override FrameResources Reads( RenderFrame frame ) => FrameResources.DepthChain | FrameResources.Untracked;

	public override void Record( RenderFrame frame, GpuContext rc, ref RenderStats stats )
	{
		// The effects depth chain resolves MSAA from sample zero only. It isn't a conservative fog cutoff.
		var hasDepthChain = frame.DepthChainScheduled && frame.Output.Target.Samples == 1;
		frame.System.Fog.Render( rc, frame.View, frame.World.FogVolumes, hasDepthChain );
	}
}
