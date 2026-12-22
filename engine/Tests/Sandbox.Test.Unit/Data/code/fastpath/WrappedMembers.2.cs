using System.IO;
using CompilingTests;
using Sandbox;

namespace TestPackage;

public class Program : IProgram
{
	public int Main( StringWriter output )
	{
		return Wrapped.Edited();
	}
}

public class Wrapped : Component
{
	public static int Edited()
	{
		var result = 1;
		return result;
	}

	[Sync] public int First { get; set; }
	public int Field;

	[Sync] public int Second { get; set; }
	[Sync] public int Third { get; set; }

	[Rpc.Broadcast]
	public void Broadcast( int value )
	{
	}

	public int Read() => Field;

	public class Nested : Component
	{
		[Sync] public int Fourth { get; set; }
	}

	public int Last;
}
