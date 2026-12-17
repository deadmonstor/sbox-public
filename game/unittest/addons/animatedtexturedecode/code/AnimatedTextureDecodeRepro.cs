using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;

public sealed class AnimatedTextureDecodeRepro : PanelComponent
{
	static readonly (string File, string Expected)[] Animations =
	[
		("counter.gif", "Counts 00 to 59, the bar fills left to right with no gaps"),
		("counter.webp", "Same as counter.gif"),
		("ball-restore-background.gif", "One ball circling, no trail"),
		("ball-blend.webp", "One ball circling, no trail"),
		("restore-previous.gif", "Red square hops around, the checkerboard stays clean"),
		("truncated.gif", "Counts until the file runs out, then holds like master"),
		("big-chain.gif", "Squares pile up, frame number top left"),
		("big-chain.webp", "Same as big-chain.gif"),
	];

	protected override void OnTreeFirstBuilt()
	{
		Panel.StyleSheet.Parse( Style );

		var grid = Panel.Add.Panel( "grid" );
		foreach ( var (file, expected) in Animations )
		{
			var card = grid.Add.Panel( "card" );
			card.Add.Panel( "frame" ).Add.Image( $"textures/{file}", "anim" );
			card.Add.Label( file, "name" );
			card.Add.Label( expected, "expected" );
		}
	}

	const string Style = """
		.grid { width: 100%; height: 100%; flex-wrap: wrap; justify-content: center; align-content: center; gap: 16px; padding: 24px; background-color: #101824; color: white; font-family: Poppins; }
		.card { flex-direction: column; align-items: center; width: 300px; padding: 12px; background-color: #1c2536; border-radius: 8px; }
		.frame { width: 256px; height: 200px; justify-content: center; align-items: center; }
		.anim { max-width: 256px; max-height: 200px; }
		.name { font-size: 16px; font-weight: bold; margin-top: 8px; }
		.expected { font-size: 13px; color: #9aa6bf; text-align: center; }
		""";
}
