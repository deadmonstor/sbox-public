using System;
using System.Collections.Generic;
using System.Text.Json;
using Editor;
using static Sandbox.Internal.GlobalToolsNamespace;

namespace EditorTests;

[TestClass, DoNotParallelize]
public class EditorSettingsTests
{
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void ShutdownSavesSettingsOnlyAfterProjectRestore( bool restored )
	{
		var originalProject = ProjectCookie;
		var originalEditor = EditorCookie;
		var settings = EditorScene.GizmoSettings;
		var originalGrid = settings.GridSpacing;
		var originalSnap = settings.SnapToGrid;
		var originalAngle = settings.AngleSpacing;
		var originalAngleSnap = settings.SnapToAngles;
		var fs = new MemoryFileSystem();
		var project = new CookieContainer( "project", true, fs );
		var editor = new CookieContainer( "tools", true, fs );
		project.StopTimer();
		editor.StopTimer();

		try
		{
			ProjectCookie = project;
			EditorCookie = editor;
			if ( restored ) EditorScene.RestoreState();
			settings.GridSpacing = 0.5f;
			settings.SnapToGrid = true;
			settings.AngleSpacing = 22.5f;
			settings.SnapToAngles = false;

			new ToolsDll().Exiting();

			var saved = new CookieContainer( "project", true, fs );
			saved.StopTimer();
			Assert.AreEqual( restored, saved.TryGet<Gizmo.SceneSettings>( "gizmo.settings", out var value ) );
			if ( restored )
			{
				Assert.AreEqual( 0.5f, value.GridSpacing );
				Assert.IsTrue( value.SnapToGrid );
				Assert.AreEqual( 22.5f, value.AngleSpacing );
				Assert.IsFalse( value.SnapToAngles );
			}
		}
		finally
		{
			settings.GridSpacing = originalGrid;
			settings.SnapToGrid = originalSnap;
			settings.AngleSpacing = originalAngle;
			settings.SnapToAngles = originalAngleSnap;
			ProjectCookie = originalProject;
			EditorCookie = originalEditor;
			EditorScene.RestoreState();
			fs.Dispose();
		}
	}

	static CookieContainer OpenVideoSettings( BaseFileSystem fs, bool noexpire = true )
	{
		var cookies = new CookieContainer( "video", noexpire, fs );
		cookies.StopTimer();
		return cookies;
	}

	[TestMethod]
	public void SavingKeepsWhatTheGameSaved()
	{
		var fs = new MemoryFileSystem();
		var editor = OpenVideoSettings( fs );
		editor.Set( "borderless", true );
		editor.Set( "vsync", false );
		editor.Set( "removed", 1 );
		editor.Save();

		var game = OpenVideoSettings( fs );
		game.Set( "borderless", false );
		game.Remove( "removed" );
		game.Save();

		editor.Set( "vsync", true );
		editor.Save();

		var saved = OpenVideoSettings( fs );
		Assert.IsFalse( saved.Get( "borderless", true ) );
		Assert.IsTrue( saved.Get( "vsync", false ) );
		Assert.IsFalse( saved.TryGet<int>( "removed", out _ ) );
	}

	[TestMethod]
	public void SettingTheSameValueKeepsWhatTheGameSaved()
	{
		var fs = new MemoryFileSystem();
		var editor = OpenVideoSettings( fs );
		editor.Set( "scale", 1 );
		editor.Save();

		var game = OpenVideoSettings( fs );
		game.Set( "scale", 2 );
		game.Save();

		// What the editor does with its saved settings on startup
		editor.Set( "scale", 1 );
		editor.Save();

		Assert.AreEqual( 2, OpenVideoSettings( fs ).Get( "scale", -1 ) );
	}

	[TestMethod]
	public void ReadingRefreshesTheExpiryButNotTheValue()
	{
		var fs = new MemoryFileSystem();
		var soon = DateTimeOffset.UtcNow.AddDays( 5 ).ToUnixTimeSeconds();
		void Write( string value ) => fs.WriteAllText( "video.json",
			JsonSerializer.Serialize( new Dictionary<string, CookieItem> { ["key"] = new() { Value = value, Timeout = soon } } ) );

		Write( "old" );
		var stale = OpenVideoSettings( fs, noexpire: false );
		Write( "new" );

		Assert.AreEqual( "old", stale.GetString( "key" ) );
		stale.Save();

		var item = JsonSerializer.Deserialize<Dictionary<string, CookieItem>>( fs.ReadAllText( "video.json" ) )["key"];
		Assert.AreEqual( "new", item.Value );
		Assert.IsTrue( item.Timeout > soon );
	}
}
