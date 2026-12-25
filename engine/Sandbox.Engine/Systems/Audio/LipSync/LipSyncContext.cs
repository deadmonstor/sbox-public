using NativeEngine;
using System.Collections.Concurrent;
using System.Threading;

namespace Sandbox;

/// <summary>
/// One OVR lipsync analysis. It has to follow a single stream of audio, it keeps a history of what it heard.
/// Requested and released on the main thread, created serially off-thread, processed on the mix thread.
/// </summary>
internal sealed class LipSyncContext
{
	const int MaxIdleContexts = 4;
	static readonly ConcurrentQueue<uint> _idle = new();
	static readonly ConcurrentQueue<LipSyncContext> _destructionQueue = new();
	static Task _lastCreation;
	static int _generation;

	readonly int _owner = _generation;
	Task _creation;
	uint? _handle;

	// Volatile so the mix thread stops using it without a lock
	volatile bool _released;

	/// <summary>
	/// The viseme weights, written by the mix thread.
	/// </summary>
	public float[] Visemes { get; } = new float[(int)OVRLipSync.Viseme.Count];

	public IReadOnlyList<float> VisemesReadOnly { get; }

	public int FrameNumber { get; private set; }
	public int FrameDelay { get; private set; }
	public float LaughterScore { get; private set; }

	public LipSyncContext()
	{
		VisemesReadOnly = Array.AsReadOnly( Visemes );
	}

	internal bool Prepare()
	{
		if ( _released ) return true;
		if ( _creation is not null ) return _creation.IsCompleted;
		if ( _lastCreation is not { IsCompleted: false } && _idle.TryDequeue( out var handle ) )
		{
			_handle = handle;
			_creation = Task.CompletedTask;
			return true;
		}

		using var flow = ExecutionContext.SuppressFlow();
		_creation = _lastCreation = (_lastCreation ?? Task.CompletedTask).ContinueWith(
			static ( _, state ) => ((LipSyncContext)state).Create(), this, TaskScheduler.Default );
		return false;
	}

	void Create()
	{
		if ( _released ) return;
		if ( _idle.TryDequeue( out var handle ) )
		{
			_handle = handle;
			return;
		}

		var result = OVRLipSyncGlobal.ovrLipSync_CreateContextEx(
			out handle, OVRLipSync.ContextProvider.Enhanced_with_Laughter, VoiceManager.SampleRate, true );
		if ( result == OVRLipSync.Result.Success )
			_handle = handle;
		else
			Log.Warning( result );
	}

	/// <summary>
	/// Stop analysing. Anything still holding this object reads the last weights.
	/// </summary>
	public void Release()
	{
		if ( _released ) return;

		_released = true;
		if ( _creation is not null ) _destructionQueue.Enqueue( this );
	}

	internal static bool PendingRelease => !_destructionQueue.IsEmpty;

	// Only after both creation and the last mix can a handle be reset for another stream.
	internal static void DrainDestructionQueue()
	{
		while ( _destructionQueue.TryDequeue( out var context ) )
		{
			if ( !context._creation.IsCompleted )
			{
				_destructionQueue.Enqueue( context );
				return;
			}
			if ( context._handle is not { } handle ) continue;

			if ( context._owner == _generation && _idle.Count < MaxIdleContexts &&
				OVRLipSyncGlobal.ovrLipSync_ResetContext( handle ) == OVRLipSync.Result.Success )
				_idle.Enqueue( handle );
			else
				OVRLipSyncGlobal.ovrLipSync_DestroyContext( handle );
		}
	}

	internal static void Clear( bool shutdown = false )
	{
		if ( _lastCreation is null ) return;
		if ( shutdown ) _lastCreation.GetAwaiter().GetResult();
		if ( _lastCreation.IsCompleted ) _lastCreation = null;

		lock ( Audio.MixingThread.LockObject )
		{
			_generation++;
			DrainDestructionQueue();
			while ( _idle.TryDequeue( out var handle ) )
				OVRLipSyncGlobal.ovrLipSync_DestroyContext( handle );
		}
	}

	/// <summary>
	/// Analyse the next buffer of audio. Mix thread only.
	/// </summary>
	internal unsafe void Process( Audio.MixBuffer buffer )
	{
		if ( _released || _creation is not { IsCompletedSuccessfully: true } || _handle is not { } handle ) return;
		if ( buffer is null || buffer.IsDisposed ) return;

		fixed ( float* pData = buffer.Buffer )

		fixed ( float* pVisemes = Visemes )
		{
			var frame = new OVRLipSync.Frame
			{
				Visemes = (IntPtr)pVisemes,
				VisemesLength = (uint)Visemes.Length,
			};

			var r = OVRLipSyncGlobal.ovrLipSync_ProcessFrameEx(
				handle,
				(IntPtr)pData,
				Audio.AudioEngine.MixBufferSize,
				OVRLipSync.AudioDataType.F32_Mono,
				ref frame );

			if ( r == OVRLipSync.Result.Success )
			{
				FrameNumber = frame.FrameNumber;
				FrameDelay = frame.FrameDelay;
				LaughterScore = frame.LaughterScore;
			}
			else
			{
				Log.Warning( r );
			}
		}
	}
}
