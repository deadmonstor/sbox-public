using Sandbox.Audio;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Threading;

namespace Sandbox.Speech;

/// <summary>
/// A speech synthesis stream. Lets you write text into speech and output it to a <see cref="SoundHandle"/>.
/// </summary>
public sealed class Synthesizer : IDisposable
{
	public record struct InstalledVoice( string Name, string Gender, string Age );

	readonly PromptBuilder builder = new();
	VoiceChoice voice;
	int? rate;
	Action<int, TimeSpan> onVisemeReached;
	bool disposed;

	/// <summary>
	/// Gets a list of currently installed voices on the user's system.
	/// </summary>
	public ReadOnlyCollection<InstalledVoice> InstalledVoices => Voices.Installed;

	/// <summary>
	/// Gets the current voice being used by <see cref="SpeechSynthesizer"/>.
	/// </summary>
	public string CurrentVoice => voice?.Resolve( Voices ) ?? Voices.Default;

	VoiceList Voices
	{
		get
		{
			ObjectDisposedException.ThrowIf( disposed, this );
			return GetWorker().Voices.GetAwaiter().GetResult();
		}
	}

	public void Dispose()
	{
		disposed = true;
		onVisemeReached = null;
	}

	/// <summary>
	/// Tries to set the voice to a matching voice name installed on the user's system.
	/// </summary>
	public Synthesizer TrySetVoice( string voiceName ) => ChooseVoice( voiceName, null, null );

	/// <summary>
	/// Tries to set the voice matching gender and age criteria.
	/// </summary>
	public Synthesizer TrySetVoice( string gender = "Male", string age = null ) => ChooseVoice( null, gender, age );

	Synthesizer ChooseVoice( string name, string gender, string age )
	{
		ObjectDisposedException.ThrowIf( disposed, this );
		var voices = GetWorker().Voices;
		voice = new( name, gender, age, voice );
		if ( voice.Previous is not null && voices.IsCompletedSuccessfully )
			voice = new( voice.Resolve( voices.Result ), null, null, null );
		return this;
	}

	/// <summary>
	/// Adds some text to the speech.
	/// </summary>
	public Synthesizer WithText( string input )
	{
		builder.AppendText( input );
		return this;
	}

	/// <summary>
	/// Registers an action to fetch all viseme data.
	/// </summary>
	public Synthesizer OnVisemeReached( Action<int, TimeSpan> action )
	{
		onVisemeReached += action;
		return this;
	}

	/// <summary>
	/// Sets the playback rate of the synthesizer.
	/// </summary>
	public Synthesizer WithRate( int rate )
	{
		ObjectDisposedException.ThrowIf( disposed, this );
		ArgumentOutOfRangeException.ThrowIfLessThan( rate, -10 );
		ArgumentOutOfRangeException.ThrowIfGreaterThan( rate, 10 );
		this.rate = rate;
		return this;
	}

	/// <summary>
	/// Adds a break to the speech.
	/// </summary>
	public Synthesizer WithBreak()
	{
		builder.AppendBreak();
		return this;
	}

	/// <summary>
	/// Queues the current speech for playback. If viseme callbacks were requested, delivers them before returning.
	/// </summary>
	public SoundHandle Play()
	{
		ObjectDisposedException.ThrowIf( disposed, this );
		if ( Application.IsHeadless ) return SoundHandle.Empty;
		ThreadSafe.AssertIsMainThread();

		var callback = onVisemeReached;
		var request = new Request( new Prompt( builder ), voice, rate, callback is null ? null : [] );
		GetWorker( request );

		// Synchronous Speak delivered these on the caller's thread, before Play returned.
		if ( callback is not null )
		{
			request.Audio.Task.GetAwaiter().GetResult();
			foreach ( var (viseme, time) in request.Visemes )
				callback( viseme, time );
		}

		return SoundHandle.PlaySpeech( request.Audio );
	}

	sealed record VoiceList( string Default, ReadOnlyCollection<InstalledVoice> Installed );

	// A failed TrySetVoice leaves the previous choice in effect, even while the voice list is loading.
	sealed record VoiceChoice( string Name, string Gender, string Age, VoiceChoice Previous )
	{
		public string Resolve( VoiceList voices )
		{
			for ( var choice = this; choice is not null; choice = choice.Previous )
			{
				for ( int i = voices.Installed.Count - 1; i >= 0; --i )
				{
					var candidate = voices.Installed[i];
					if ( choice.Matches( candidate ) ) return candidate.Name;
				}
			}
			return voices.Default;
		}

		bool Matches( InstalledVoice candidate )
		{
			if ( Name is not null ) return candidate.Name.Equals( Name, StringComparison.InvariantCulture );
			return candidate.Gender.Equals( Gender, StringComparison.InvariantCulture ) &&
				(string.IsNullOrEmpty( Age ) || candidate.Age.Equals( Age, StringComparison.InvariantCulture ));
		}
	}

	sealed record Request( Prompt Prompt, VoiceChoice Voice, int? Rate, List<(int, TimeSpan)> Visemes )
	{
		public readonly TaskCompletionSource<PcmClip> Audio = new();
	}

	static readonly Lock gate = new();
	static Worker worker;

	static Worker GetWorker( Request request = null )
	{
		lock ( gate )
		{
			worker ??= new Worker();
			if ( request is not null ) worker.Queue.Add( request );
			return worker;
		}
	}

	internal static void Reset()
	{
		lock ( gate )
		{
			worker?.Stop();
			worker = null;
		}
	}

	// One owner for SAPI, including its voice cache, event handlers and COM teardown. Don't inherit the game's context.
	sealed class Worker
	{
		public readonly BlockingCollection<Request> Queue = new();
		readonly TaskCompletionSource<VoiceList> voices = new();
		public Task<VoiceList> Voices => voices.Task;
		volatile Request current;

		public Worker()
		{
			new Thread( Run ) { IsBackground = true, Name = "Speech Synthesis" }.UnsafeStart();
		}

		public void Stop()
		{
			Queue.CompleteAdding();
			current?.Audio.TrySetCanceled();
		}

		void Run()
		{
			try
			{
				using var output = new MemoryStream();
				using var synth = new SpeechSynthesizer();
				var installed = synth.GetInstalledVoices().Where( x => x.Enabled ).Select( x => x.VoiceInfo )
					.Select( x => new InstalledVoice( x.Name, x.Gender.ToString(), x.Age.ToString() ) ).ToList();
				var catalog = new VoiceList( synth.Voice.Name, installed.AsReadOnly() );
				var defaultRate = synth.Rate;
				voices.SetResult( catalog );
				var format = new SpeechAudioFormatInfo( (int)AudioEngine.SamplingRate, AudioBitsPerSample.Sixteen, System.Speech.AudioFormat.AudioChannel.Mono );

				while ( Queue.TryTake( out var request, Timeout.Infinite ) )
				{
					current = request;
					try
					{
						if ( Queue.IsAddingCompleted ) request.Audio.TrySetCanceled();
						if ( request.Audio.Task.IsCanceled ) continue;

						var name = request.Voice?.Resolve( catalog ) ?? catalog.Default;
						if ( name != synth.Voice.Name ) synth.SelectVoice( name );
						synth.Rate = request.Rate ?? defaultRate;
						output.SetLength( 0 );
						synth.SetOutputToAudioStream( output, format );
						Speak( synth, request );
						if ( request.Audio.Task.IsCanceled ) continue;

						request.Audio.TrySetResult( new PcmClip( output.GetBuffer(), SoundFormat.PCM16, 1, (int)AudioEngine.SamplingRate, (int)output.Length / sizeof( short ), -1, 0 ) );
					}
					catch ( Exception e )
					{
						request.Audio.TrySetException( e );
					}
					finally
					{
						current = null;
					}
				}
			}
			catch ( Exception e )
			{
				lock ( gate )
				{
					if ( worker == this ) worker = null;
				}
				if ( voices.TrySetException( e ) ) Log.Warning( voices.Task.Exception, "Failed to initialize speech synthesis" );
				else Log.Warning( e, "Speech synthesis stopped" );
				while ( Queue.TryTake( out var request ) )
				{
					if ( request.Visemes is null ) request.Audio.TrySetCanceled();
					else request.Audio.TrySetException( e );
				}
			}
			finally
			{
				lock ( gate ) Queue.Dispose();
			}
		}

		static void Speak( SpeechSynthesizer synth, Request request )
		{
			var finished = new TaskCompletionSource();
			void Viseme( object sender, VisemeReachedEventArgs args ) => request.Visemes.Add( (args.Viseme, args.AudioPosition) );
			void Completed( object sender, SpeakCompletedEventArgs args )
			{
				if ( args.Error is not null ) finished.SetException( args.Error );
				else finished.SetResult();
			}

			if ( request.Visemes is not null ) synth.VisemeReached += Viseme;
			synth.SpeakCompleted += Completed;
			try
			{
				synth.SpeakAsync( request.Prompt );
				if ( Task.WaitAny( finished.Task, request.Audio.Task ) == 1 )
					synth.SpeakAsyncCancel( request.Prompt );
				finished.Task.GetAwaiter().GetResult();
			}
			finally
			{
				synth.SpeakCompleted -= Completed;
				if ( request.Visemes is not null ) synth.VisemeReached -= Viseme;
			}
		}
	}
}
