using Sandbox;
using Sandbox.Tasks;
using System;
using System.IO;
using System.Linq;

namespace Facepunch.ProjectBuild;

class Program
{
	/// <summary>
	/// Builds a project for distribution or builds a bundled addon.
	/// </summary>
	[STAThread]
	public static int Main( string[] args )
	{
		var projectPath = GetArgument( args, "--project" ) ?? "addons/menu/.sbproj";
		var outputPath = GetArgument( args, "--out" );

		if ( !string.IsNullOrEmpty( outputPath ) )
		{
			outputPath = Path.GetFullPath( outputPath );
		}

		var bundled = Array.IndexOf( args, "--bundled" ) >= 0;
		Project.SkipEditorCompilation = bundled || Array.IndexOf( args, "--runtime-only" ) >= 0;

		using var appSystem = new ToolAppSystem();
		if ( !Application.IsEditor )
			throw new InvalidOperationException( "ProjectBuild requires tool mode so every dependency compiles from source." );

		if ( bundled )
			return BuildProjects( Project.BundledProjects.Select( Path.GetFullPath ).ToArray(), null );

		return BuildProjects( [Path.GetFullPath( projectPath )], outputPath );
	}

	static string GetArgument( string[] args, string name )
	{
		var i = Array.IndexOf( args, name );
		return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
	}

	// Compile the whole set before writing any project. The existing addon packaging
	// already includes the .bin directory under each project root.
	static int BuildProjects( string[] paths, string outputPath )
	{
		var projects = paths.Select( path => Project.AddFromFile( path ) ).ToArray();
		foreach ( var project in projects )
		{
			var compiler = project.Compiler;
			if ( compiler is null )
			{
				Console.Error.WriteLine( $"ProjectBuild: {project.ConfigFilePath} has no code to compile" );
				return 1;
			}

			compiler.SetConfiguration( compiler.GetConfiguration() with { ReleaseMode = Compiler.ReleaseMode.Release } );
			if ( Project.BundledProjectPath( project.ConfigFilePath ) is { } bundled )
			{
				compiler.PrepareCacheKey = bundled != Project.MenuProject;
				compiler.DiskCache = null;
				compiler.UseAbsoluteSourcePaths = false;
			}
		}

		if ( !SyncContext.RunBlocking( Project.CompileAsync() ) ) return 1;

		foreach ( var project in projects )
		{
			var directory = outputPath ?? Path.Combine( project.GetRootPath(), ".bin" );
			if ( Project.BundledProjectPath( project.ConfigFilePath ) is { } bundled )
			{
				Directory.CreateDirectory( directory );
				var output = project.Compiler.Output;
				output.WritePrecompiled( directory, bundled == Project.SandboxProject );
				if ( bundled == Project.SandboxProject && !BuildJoinAssembly( output, directory ) )
					return 1;
			}
			else if ( !CopyCompilerOutput( project, directory ) )
			{
				return 1;
			}
			Console.WriteLine( $"ProjectBuild: compiled to {directory}" );
		}
		return 0;
	}

	static bool BuildJoinAssembly( CompilerOutput output, string directory )
	{
		var bytes = output.GetArchiveBytes();
		var archive = new CodeArchive( bytes );
		using var group = new CompileGroup( "server" ) { IsRuntime = true, OptimizeArchives = true };
		var compiler = group.GetOrCreateCompiler( archive.CompilerName );
		compiler.PrepareCacheKey = true;
		compiler.UpdateFromArchive( archive, bytes );
		if ( !SyncContext.RunBlocking( group.BuildAsync() ) )
		{
			Console.Error.WriteLine( group.BuildResult.BuildDiagnosticsString() );
			return false;
		}

		var path = Path.Combine( directory, $"{compiler.AssemblyName}.cll" );
		compiler.Output.WritePrecompiledAssembly( CompilerOutput.JoinAssemblyPath( path ) );
		return true;
	}

	/// <summary>
	/// Copies a project's assemblies to the requested output directory.
	/// </summary>
	static bool CopyCompilerOutput( Project project, string outputPath )
	{
		var copied = 0;

		foreach ( var assembly in project.AssemblyFileSystem.FindFile( "", "*.dll", true ) )
		{
			var bytes = project.AssemblyFileSystem.ReadAllBytes( assembly ).ToArray();
			System.IO.Directory.CreateDirectory( outputPath );
			System.IO.File.WriteAllBytes( Path.Combine( outputPath, Path.GetFileName( assembly ) ), bytes );
			copied++;
		}

		if ( copied == 0 )
		{
			Console.Error.WriteLine(
				$"ProjectBuild: {project.Config?.FullIdent ?? project.GetRootPath()} compiled no assemblies - " +
				$"nothing to copy to {Path.Combine( project.GetRootPath(), ".bin" )}" );
			return false;
		}

		Console.WriteLine( $"ProjectBuild: copied {copied} assemblies for {project.Config?.FullIdent}" );
		return true;
	}
}
