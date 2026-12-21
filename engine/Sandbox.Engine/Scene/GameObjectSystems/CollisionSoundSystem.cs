using Sandbox.Engine;

namespace Sandbox;

/// <summary>
/// This system exists to collect pending collision sounds and filter them into a unique set, to avoid
/// unnesssary sounds playing, when they're going to be making the same sound anyway.
/// </summary>
[Expose]
public sealed partial class CollisionSoundSystem : GameObjectSystem<CollisionSoundSystem>, ISceneCollisionEvents, IScenePhysicsEvents
{
	record struct PendingSound( Surface Surface, Vector3 Position, float Speed, bool Networked );

	private readonly List<PendingSound> Pending = [];
	private readonly List<PendingSound> Received = [];

	public CollisionSoundSystem( Scene scene ) : base( scene )
	{
		Listen( Stage.FinishUpdate, 100, ProcessQueue, "CollisionSoundSystem Queue" );
		Listen( Stage.FinishUpdate, 110, UpdateFriction, "CollisionSoundSystem Friction" );
	}

	/// <summary>
	/// Register this physics collision with the sound system
	/// </summary>
	public void RegisterCollision( in Collision collision )
	{
		var self = collision.Self;
		var other = collision.Other;

		if ( !self.Body.EnableCollisionSounds ) return;
		if ( !other.Body.EnableCollisionSounds ) return;

		// Assume networked if colliding with an object replicated to clients
		var networkRoot = other.GameObject?.NetworkRoot;
		var networked = networkRoot is { NetworkMode: NetworkMode.Object } && networkRoot.Network?.IsProxy == false;

		AddShapeCollision( other.Shape, other.Surface, collision.Contact, networked );
		AddShapeCollision( self.Shape, self.Surface, collision.Contact, networked );
	}

	void ISceneCollisionEvents.OnCollisionHit( Collision collision )
	{
		RegisterCollision( collision );
	}

	/// <summary>
	/// Add a collision sound for this shape
	/// </summary>
	public void AddShapeCollision( PhysicsShape shape, Surface surface, in Vector3 position, float speed, bool networked )
	{
		if ( !shape.IsValid() ) return;
		if ( !shape.Body.IsValid() ) return;
		if ( !shape.Body.EnableCollisionSounds ) return;

		Enqueue( Pending, new PendingSound( surface, position, speed, networked ) );
	}

	static void Enqueue( List<PendingSound> queue, in PendingSound sound )
	{
		if ( sound.Speed < 100.0f ) return;
		if ( sound.Surface is null ) return;

		// If we have more than 4, remove any that are slower/less significant
		if ( queue.Count > 4 && RemoveSlowerThan( queue, sound.Speed ) == 0 )
			return;

		// check for redundancies
		for ( int i = 0; i < queue.Count; i++ )
		{
			if ( queue[i].Surface.Index != sound.Surface.Index ) continue;
			if ( queue[i].Speed >= sound.Speed ) return;

			queue[i] = sound;
			return;
		}

		queue.Add( sound );
	}

	static int RemoveSlowerThan( List<PendingSound> queue, float speed )
	{
		var kept = 0;
		for ( int i = 0; i < queue.Count; i++ )
		{
			if ( queue[i].Speed < speed ) continue;
			queue[kept++] = queue[i];
		}

		var removed = queue.Count - kept;
		queue.RemoveRange( kept, removed );
		return removed;
	}

	public void AddShapeCollision( PhysicsShape shape, Surface surface, in PhysicsContact contact, bool networked )
	{
		AddShapeCollision( shape, surface, contact.Point, MathF.Abs( contact.NormalSpeed ), networked );
	}

	RealTimeSince lastRan = 0;

	/// <summary>
	/// Create the pending sounds
	/// </summary>
	void ProcessQueue()
	{
		using var _ = PerformanceStats.Timings.Audio.Scope();

		if ( lastRan < 0.05f ) return;
		lastRan = 0;

		foreach ( var pending in Pending )
		{
			if ( pending.Surface is null ) continue;

			if ( !pending.Networked )
			{
				pending.Surface.PlayCollisionSound( pending.Position, pending.Speed );
			}
			else if ( Networking.System?.ServerProtocol == Protocol.LegacyNetwork )
			{
				PlayCollisionSound( (ushort)pending.Surface.Index, pending.Position, pending.Speed );
			}
			else
			{
				PlayCollisionSound( pending.Surface.NameHash, pending.Position, pending.Speed );
			}
		}

		Pending.Clear();

		foreach ( var received in Received )
		{
			received.Surface.PlayCollisionSound( received.Position, received.Speed );
		}

		Received.Clear();
	}

	void OnCollisionSoundRpc( Surface surface, in Vector3 position, float speed )
	{
		if ( Rpc.Caller == Connection.Local || Rpc.Caller.IsHost )
		{
			surface?.PlayCollisionSound( position, speed );
			return;
		}

		if ( !position.IsFinite || !float.IsFinite( speed ) ) return;

		Enqueue( Received, new PendingSound( surface, position, MathF.Min( speed, 1000.0f ), false ) );
	}

	// Keep the original method and signature for protocol 1132 peers without surface hashes.
	[Rpc.Broadcast( NetFlags.Unreliable )]
	private void PlayCollisionSound( ushort index, Vector3 pos, float speed )
	{
		OnCollisionSoundRpc( Surface.FindByIndex( index ), pos, speed );
	}

	[Rpc.Broadcast( NetFlags.Unreliable )]
	private void PlayCollisionSound( uint surfaceHash, Vector3 pos, float speed )
	{
		OnCollisionSoundRpc( Surface.FindByNameHash( surfaceHash ), pos, speed );
	}

	public override void Dispose()
	{
		DisposeFriction();
		base.Dispose();
	}
}
