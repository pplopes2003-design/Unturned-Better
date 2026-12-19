////////////////////////////////////////////////////////////////////////////////////////
// This file is part of the U3 SDK: https://github.com/smartlydressedgames/u3-sdk/    //
// Please refer to the included LICENSE.txt for copyright notice and license details. //
////////////////////////////////////////////////////////////////////////////////////////
using System;
using UnityEngine;

namespace SDG.Unturned
{
	/// <summary>
	/// Opt-in server-side decision adapter for a future mobile humanoid entity.
	/// The host remains responsible for perception, navigation, damage and replication.
	/// </summary>
	[DisallowMultipleComponent]
	public sealed class MobileNPCBrainDriver : MonoBehaviour
	{
		private MobileNPCBrain brain;
		private MobileNPCTactics tactics;
		private readonly MobileNPCPlayerKnowledge playerKnowledge = new MobileNPCPlayerKnowledge();
		private bool investigatingPlayerClue;
		// A heard footstep is a provisional hypothesis, not a persistent
		// crouch/stealth command after actual visual recognition.
		private bool investigatingFootstepOnly;
		private float nextDefensiveReplanAt;
		private float retreatTrackingStartedAt = -1f;
		private float retreatLastProgressAt;
		private float retreatBestDistance = float.PositiveInfinity;
		private Vector3 trackedRetreatDestination;
		private float flankTrackingStartedAt = -1f;
		private float flankLastProgressAt;
		private float flankBestDistance = float.PositiveInfinity;
		private Vector3 trackedFlankDestination;
		private bool flankArrivalRecorded;
		private Vector3 lastDefensiveThreatPosition;
		private float nextStalkPlanAt;
		private float ambushArmedUntil;
		private float ambushAttackUnlockAt;
		private Transform ambushTarget;
		public enum AmbushMethod { None, Ranged, CloseAssault }
		private AmbushMethod ambushMethod;
		private float ambushMethodExpiresAt;
		public AmbushMethod CurrentAmbushMethod =>
			ambushMethod != AmbushMethod.None && Time.time < ambushMethodExpiresAt
			? ambushMethod : AmbushMethod.None;
		public bool HoldRangedFireForCloseAssault => CurrentAmbushMethod == AmbushMethod.CloseAssault
			&& brain != null && brain.Target == ambushTarget;
		/// <summary>Combat must wait for a finite visual confirmation/ready interval.</summary>
		public bool IsAmbushPreparing => Provider.isServer && hasInitialized && ambushTarget != null
			&& Time.time < ambushAttackUnlockAt
			&& tactics != null && tactics.CurrentGoal != MobileNPCTactics.Goal.Retreat
			&& tactics.CurrentGoal != MobileNPCTactics.Goal.SeekCover;
		private bool hasInitialized;
		private bool hasPublishedDecision;
		private float nextTacticalAuditAt;
		private bool lastHasDestination;
		private Vector3 lastDestination;
		private MobileNPCBrain.State lastState;
		private MobileNPCTactics.Goal lastGoal;

		public event System.Action<MobileNPCBrain.State, MobileNPCTactics.Goal, bool, Vector3> DecisionUpdated;

		public MobileNPCBrain.State CurrentState => brain != null ? brain.CurrentState : MobileNPCBrain.State.Idle;
		public MobileNPCTactics.Goal CurrentGoal => tactics != null ? tactics.CurrentGoal : MobileNPCTactics.Goal.None;
		public Transform Target => brain != null ? brain.Target : null;

		// Central movement ownership: decision state is authoritative even
		// when the chosen action has no destination (aim, reload, search
		// pause, or withdrawal waiting for verified ground).
		public enum MovementOwner
		{
			Routine,
			Investigation,
			Combat,
			Tactical,
			DefensivePending
		}

		public MovementOwner CurrentMovementOwner
		{
			get
			{
				if (IsDefensiveMovementPending)
					return MovementOwner.DefensivePending;
				if (tactics != null && tactics.CurrentGoal != MobileNPCTactics.Goal.None)
					return MovementOwner.Tactical;
				if (brain != null && (brain.CurrentState == MobileNPCBrain.State.Pursuing
					|| brain.Target != null))
					return MovementOwner.Combat;
				if (brain != null && brain.CurrentState == MobileNPCBrain.State.Investigating)
					return MovementOwner.Investigation;
				return MovementOwner.Routine;
			}
		}
		public bool RoutineMayControlMovement => CurrentMovementOwner == MovementOwner.Routine;


		/// <summary>
		/// Single authority for offensive action eligibility. Tactical movement,
		/// weapon execution and body pose may change independently, but none may
		/// cancel the selected victim simply to start a new attack animation.
		/// The executors still enforce their own range, sight, fire mode, ammo,
		/// friendly-fire and collision checks.
		/// </summary>
		public bool CanExecuteRangedAttackServer => Provider.isServer && hasInitialized
			&& brain != null && brain.CurrentState == MobileNPCBrain.State.Pursuing
			&& brain.Target != null && !IsAmbushPreparing
			&& !HoldRangedFireForCloseAssault;
		// Retreat does not disable defensive gunfire. The ranged executor
		// still verifies firsthand visibility, ammo, range, safe muzzle
		// trajectory and target eligibility before any actual shot.

		public bool CanExecuteMeleeAttackServer => Provider.isServer && hasInitialized
			&& brain != null && brain.CurrentState == MobileNPCBrain.State.Pursuing
			&& brain.Target != null && !IsAmbushPreparing;

		// Defensive decision without a verified safe destination MUST NOT
		// inherit the pursuit waypoint. The NPC may still return fire, but
		// cannot automatically rush its attacker while choosing an exit.
		public bool IsDefensiveMovementPending => tactics != null
			&& (tactics.CurrentGoal == MobileNPCTactics.Goal.Retreat
				|| tactics.CurrentGoal == MobileNPCTactics.Goal.SeekCover)
			&& !tactics.HasTacticalDestination;
		public bool HasDestination => !IsDefensiveMovementPending
			&& (tactics != null && tactics.HasTacticalDestination
				|| brain != null && brain.HasDestination);
		public Vector3 Destination => IsDefensiveMovementPending ? transform.position
			: tactics != null && tactics.HasTacticalDestination
				? tactics.TacticalDestination
				: brain != null && brain.HasDestination ? brain.Destination : transform.position;

		public void InitializeServer(Vector3 spawnPosition)
		{
			if (!Provider.isServer)
			{
				return;
			}

			if (brain == null)
			{
				brain = new MobileNPCBrain();
				tactics = new MobileNPCTactics();
			}

			brain.SetSpawnPosition(spawnPosition);
			brain.Reset();
			playerKnowledge.Clear();
			investigatingPlayerClue = false;
			investigatingFootstepOnly = false;
			listenUntil = 0f;
			ambushArmedUntil = 0f;
			ambushAttackUnlockAt = 0f;
			ambushTarget = null;
			ambushMethod = AmbushMethod.None;
			ambushMethodExpiresAt = 0f;
			tactics.ClearGoal();
			hasInitialized = true;
			MobileNPCRegistry.Register(this);
			hasPublishedDecision = false;
			PublishDecisionIfChanged();
		}

		public void ReportVisibleTarget(Transform target)
		{
			if (!CanAcceptServerInput || target == null)
			{
				return;
			}

			// This observation is sourced exclusively from confirmed server vision.
			// Other NPCs/zombies still use the existing brain without player hints.
			Player visiblePlayer = target.GetComponent<Player>();
			if (visiblePlayer == null)
				visiblePlayer = target.GetComponentInParent<Player>();
			if (visiblePlayer != null && visiblePlayer.life != null && !visiblePlayer.life.isDead)
			{
				playerKnowledge.ObserveSight(visiblePlayer.transform.position, Time.time);
				MobileNPCRadioOutbox radioOutbox = GetComponent<MobileNPCRadioOutbox>();
				if (radioOutbox != null)
					radioOutbox.TryQueueObservedContact(visiblePlayer.transform.position);
				MobileNPCHumanoidDisposition ownDisposition = GetComponent<MobileNPCHumanoidDisposition>();
				if (ownDisposition != null && ownDisposition.CanEngagePlayers)
				{
					MobileNPCGroupMember group = GetComponent<MobileNPCGroupMember>();
					if (group != null)
						group.BroadcastPlayerContactServer(visiblePlayer.transform.position);
				}
			}

			// Ambush readiness is only armed by an actual concealed approach.
			// Repeated perception scans do not reset its countdown.
			// A personally observed hostile contact preempts noncombat
			// tactical errands, not defensive cover, retreat or a committed
			// fighting maneuver. Clear those assignments before publishing
			// the pursuit state, so a stale loot/raid waypoint cannot keep
			// steering the NPC through the gunfight.
			if (tactics.CurrentGoal == MobileNPCTactics.Goal.Regroup
				|| tactics.CurrentGoal == MobileNPCTactics.Goal.Loot
				|| tactics.CurrentGoal == MobileNPCTactics.Goal.Investigate
				|| tactics.CurrentGoal == MobileNPCTactics.Goal.Reinforce
				|| tactics.CurrentGoal == MobileNPCTactics.Goal.RaidStaging)
				tactics.ClearGoal();
			bool wasStalking = tactics.CurrentGoal == MobileNPCTactics.Goal.Stalk;
			if (wasStalking)
			{
				tactics.ClearGoal();
				ambushArmedUntil = Time.time + 2.0f;
			}
			if (Time.time < ambushArmedUntil && ambushTarget == null)
			{
				MobileNPCHumanoidDisposition disposition = GetComponent<MobileNPCHumanoidDisposition>();
				Vector3 delta = target.position - transform.position;
				delta.y = 0f;
				if (disposition != null
					&& disposition.CurrentRole == MobileNPCHumanoidDisposition.Role.Hostile
					&& delta.sqrMagnitude <= 18f * 18f
					&& delta.sqrMagnitude >= 2f * 2f)
				{
					MobileNPCHumanoidRangedCombat ranged = GetComponent<MobileNPCHumanoidRangedCombat>();
					bool gunUsable = ranged != null && ranged.SelectedGunAsset != null
						&& ranged.RoundsRemaining > 0;
					// A six-metre "close assault" used to suppress a perfectly
					// usable rifle for several seconds while the NPC could not
					// actually reach its victim with a punch. Prefer the real gun
					// whenever it has ammunition; only unarmed combatants
					// prepare a close assault. The melee executor still verifies
					// actual reach and forward arc for every strike.
					bool closeEnough = delta.sqrMagnitude <= 6f * 6f;
					if (gunUsable)
						ambushMethod = AmbushMethod.Ranged;
					else if (closeEnough)
						ambushMethod = AmbushMethod.CloseAssault;
					else
						ambushMethod = AmbushMethod.None;

					// No usable attack opportunity means abandon the planned ambush.
					// Ordinary pursuit can still begin if the enemy is confirmed.
					if (ambushMethod != AmbushMethod.None)
					{
						ambushTarget = target;
						ambushMethodExpiresAt = Time.time + 4f;
						ambushAttackUnlockAt = Time.time + UnityEngine.Random.Range(0.45f, 0.85f);
						Debug.Log("[MobileNPCBrainDriver] Visible-target ambush method="
							+ ambushMethod + " with brief ready delay.", this);
					}
					ambushArmedUntil = 0f;
				}
			}
			investigatingPlayerClue = false;
			listenUntil = 0f;
			brain.ReportVisibleTarget(target, Time.time);
			// Seeing an attacker again does not magically make a
			// previously chosen escape route unnecessary. Keep the
			// time-bounded retreat/cover commitment; re-evaluate once
			// safety is reached or the tactical goal actually expires.
			// A real current visual target plus a genuine recent wound can
			// justify a HELP request. A past unseen attacker, mere sound clue,
			// or group-wide knowledge never creates this radio message.
			MobileNPCRadioOutbox supportRadio = GetComponent<MobileNPCRadioOutbox>();
			supportRadio?.TryQueueCombatReinforcementsServer(target);
			PublishDecisionIfChanged();
		}

		// Innate acoustic knowledge belongs to the agent's decision rules,
		// not its learnable experience records. Acoustic category does NOT
		// reveal an actor's identity or hidden transform.
		public enum InnateSoundClass { Unknown, ZombieGrowl, Gunshot, Footsteps }
		public enum SuspectedSoundThreat { Unknown, Zombie, ArmedSurvivorPossible, SurvivorPossible }
		public static SuspectedSoundThreat InterpretSound(InnateSoundClass sound)
		{
			switch (sound)
			{
				case InnateSoundClass.ZombieGrowl: return SuspectedSoundThreat.Zombie;
				case InnateSoundClass.Gunshot: return SuspectedSoundThreat.ArmedSurvivorPossible;
				case InnateSoundClass.Footsteps: return SuspectedSoundThreat.SurvivorPossible;
				default: return SuspectedSoundThreat.Unknown;
			}
		}

		/// <summary>Only callers that really recognized the sound may label it.
		/// Hearing a growl suggests a zombie, never its subtype or exact position.
		/// Unknown sounds retain the existing generic investigation path.</summary>
		public void ReportClassifiedNoiseServer(Vector3 approximatePosition,
			InnateSoundClass sound, float confidence, float duration = 25f)
		{
			if (!CanAcceptServerInput || !IsFiniteSquadPoint(approximatePosition)
				|| float.IsNaN(confidence) || float.IsInfinity(confidence)
				|| confidence < 0.12f)
				return;
			if (sound == InnateSoundClass.Footsteps)
			{
				ReportPlayerFootstepClue(approximatePosition, confidence);
				return;
			}
			// No new sound may override directly observed targets, retreat,
			// cover, group advances or a search already in progress.
			if (brain.CurrentState == MobileNPCBrain.State.Pursuing
				|| brain.CurrentState == MobileNPCBrain.State.Investigating
				|| brain.CurrentState == MobileNPCBrain.State.Following
				|| tactics.CurrentGoal != MobileNPCTactics.Goal.None)
				return;
			MobileNPCHumanoidPerception eyes = GetComponent<MobileNPCHumanoidPerception>();
			if (eyes != null && (eyes.VisiblePlayer != null
				|| eyes.VisibleNPC != null || eyes.VisibleZombie != null))
				return;
			// Growls are not proof that combat is necessary: shorter,
			// cautious investigation. Gunfire calls for longer surveillance.
			float investigationTime = sound == InnateSoundClass.ZombieGrowl
				? Mathf.Min(duration, 12f) : Mathf.Min(duration, 25f);
			ReportNoise(approximatePosition, investigationTime);
			listeningClue = approximatePosition;
			listenUntil = Time.time + (sound == InnateSoundClass.ZombieGrowl ? 1.3f : 0.8f);
		}

		public void ReportNoise(Vector3 position, float duration = 25.0f)
		{
			if (!CanAcceptServerInput)
			{
				return;
			}

			// Genuine nearby noise interrupts optional noncombat regroup.
			if (tactics.CurrentGoal == MobileNPCTactics.Goal.Regroup)
				tactics.ClearGoal();
			investigatingPlayerClue = false;
			investigatingFootstepOnly = false;
			brain.ReportNoise(position, Time.time, duration);
			PublishDecisionIfChanged();
		}

		private float nextFootstepInvestigationAt;
		private float nextGroupContactAt;
		private float listenUntil;
		private Vector3 listeningClue;

		/// <summary>Briefly stop and crouch to discriminate an uncertain sound before searching.</summary>
		public bool IsListening => Provider.isServer && hasInitialized && Time.time < listenUntil
			&& (GetComponent<MobileNPCHumanoidPerception>() is MobileNPCHumanoidPerception perception
				&& perception.VisiblePlayer == null)
			&& brain != null && brain.CurrentState != MobileNPCBrain.State.Pursuing
			&& tactics != null && tactics.CurrentGoal != MobileNPCTactics.Goal.Retreat
			&& tactics.CurrentGoal != MobileNPCTactics.Goal.SeekCover;
		public Vector3 ListeningClue => listeningClue;

		/// <summary>
		/// Respond to an audible *approximate* clue. This never assigns a visible
		/// target or supplies the player's live Transform to the combat brain.
		/// Repeated footfalls cannot perpetually reset an active search timer.
		/// </summary>
		public void ReportPlayerFootstepClue(Vector3 approximatePosition, float confidence)
		{
			if (!CanAcceptServerInput || Time.time < nextFootstepInvestigationAt
				|| float.IsNaN(confidence) || float.IsInfinity(confidence)
				|| confidence < 0.12f)
				return;
			MobileNPCHumanoidVitals vitals = GetComponent<MobileNPCHumanoidVitals>();
			if (vitals != null && vitals.IsDead)
				return;
			if (brain.CurrentState == MobileNPCBrain.State.Pursuing && brain.Target != null)
				return;
			// A provisional footfall may start one finite search, never renew it
			// on every step. Visible contact, a prior investigation, companion
			// escort and survival/combat errands outrank uncertain footsteps.
			if (brain.CurrentState == MobileNPCBrain.State.Investigating
				|| brain.CurrentState == MobileNPCBrain.State.Following
				|| tactics.CurrentGoal != MobileNPCTactics.Goal.None
					&& tactics.CurrentGoal != MobileNPCTactics.Goal.Regroup)
				return;
			// The visible player is stronger evidence than a guessed footstep.
			// In particular peaceful NPCs must not duck merely because their
			// visible, nonhostile neighbor takes a step.
			MobileNPCHumanoidPerception perception = GetComponent<MobileNPCHumanoidPerception>();
			if (perception != null && perception.VisiblePlayer != null)
				return;
			// Quiet, ambiguous sound: listen and wait for further evidence rather
			// than always walking to a potentially false position.
			if (tactics.CurrentGoal == MobileNPCTactics.Goal.Regroup)
				tactics.ClearGoal();
			float clarity = Mathf.Clamp01(confidence);
			nextFootstepInvestigationAt = Time.time + Mathf.Lerp(4f, 2.5f, clarity);
			listenUntil = Time.time + Mathf.Lerp(1.4f, 0.55f, clarity);
			listeningClue = approximatePosition;
			playerKnowledge.ObserveSound(approximatePosition, clarity, Time.time);
			if (clarity >= 0.25f)
			{
				brain.ReportNoise(approximatePosition, Time.time, 10f);
				investigatingPlayerClue = true;
				investigatingFootstepOnly = true;
			}
			PublishDecisionIfChanged();
		}

		/// <summary>
		/// A visually identified nonhostile player cancels ONLY an investigation
		/// that began from uncertain footsteps. It does not revoke a genuine
		/// defensive goal, a hostile target or an unrelated supply/escort task.
		/// </summary>
		public void ReportNonThreateningPlayerSightServer()
		{
			if (!CanAcceptServerInput)
				return;
			listenUntil = 0f;
			if (investigatingFootstepOnly
				&& brain.CurrentState == MobileNPCBrain.State.Investigating
				&& tactics.CurrentGoal == MobileNPCTactics.Goal.None)
			{
				brain.Reset();
				investigatingPlayerClue = false;
			}
			investigatingFootstepOnly = false;
			PublishDecisionIfChanged();
		}

		/// <summary>
		/// Consumes an ally's approximate verbal report, not a visual acquisition.
		/// May orient/investigate only while free to do so; cannot interrupt an
		/// active fight, protective cover, retreat or companion following.
		/// </summary>
		public void ReportGroupPlayerContactClue(Vector3 approximatePosition, float confidence)
		{
			if (!CanAcceptServerInput || Time.time < nextGroupContactAt
				|| float.IsNaN(confidence) || float.IsInfinity(confidence)
				|| confidence < 0.2f
				|| float.IsNaN(approximatePosition.x) || float.IsInfinity(approximatePosition.x)
				|| float.IsNaN(approximatePosition.y) || float.IsInfinity(approximatePosition.y)
				|| float.IsNaN(approximatePosition.z) || float.IsInfinity(approximatePosition.z)
				|| brain.CurrentState == MobileNPCBrain.State.Pursuing
				|| brain.CurrentState == MobileNPCBrain.State.Following
				// A radio/voice report cannot repeatedly reset an existing
				// firsthand investigation nor its original search deadline.
				|| brain.CurrentState == MobileNPCBrain.State.Investigating
				|| tactics.CurrentGoal != MobileNPCTactics.Goal.None
					&& tactics.CurrentGoal != MobileNPCTactics.Goal.Regroup)
				return;

			MobileNPCHumanoidVitals vitals = GetComponent<MobileNPCHumanoidVitals>();
			if (vitals != null && vitals.IsDead)
				return;
			// A firsthand sighting outranks uncertain verbal directions. If
			// the same player is visibly harmless, no stealth/listening
			// should be triggered just because a teammate shouts a bearing.
			MobileNPCHumanoidPerception perception = GetComponent<MobileNPCHumanoidPerception>();
			if (perception != null && perception.VisiblePlayer != null)
				return;
			if (tactics.CurrentGoal == MobileNPCTactics.Goal.Regroup)
				tactics.ClearGoal();
			nextGroupContactAt = Time.time + 6f;
			playerKnowledge.ObserveReport(approximatePosition, confidence, Time.time);
			brain.ReportNoise(approximatePosition, Time.time, 12f);
			investigatingPlayerClue = true;
			listeningClue = approximatePosition;
			listenUntil = Time.time + 0.65f;
			PublishDecisionIfChanged();
		}

		/// <summary>
		/// Squad advance is a short, speculative movement toward an ally's
		/// approximate verbal bearing, NOT pursuit of a target Transform. Require
		/// safe ground, clear close-range corridor and cover from the reported area.
		/// Failing to validate any candidate leaves the normal investigation intact.
		/// </summary>
		public bool TryStartSquadAdvance(Vector3 approximateClue)
		{
			if (!CanAcceptServerInput || brain.CurrentState != MobileNPCBrain.State.Investigating
				|| tactics.CurrentGoal != MobileNPCTactics.Goal.None
				|| IsListening || !IsFiniteSquadPoint(approximateClue))
				return false;
			Vector3 direction = approximateClue - transform.position;
			direction.y = 0f;
			if (direction.sqrMagnitude < 64f || direction.sqrMagnitude > 1225f)
				return false;
			direction.Normalize();
			Vector3 lateral = Vector3.Cross(Vector3.up, direction).normalized;
			for (int i = 0; i < 4; ++i)
			{
				float side = i % 2 == 0 ? 1f : -1f;
				float forward = i < 2 ? 4.5f : 3f;
				Vector3 proposed = transform.position + direction * forward + lateral * side * 2.5f;
				if (!MobileNPCSpawnService.TryFindSafeGroundPosition(proposed, 5f, 5f,
					RayMasks.BLOCK_COLLISION, 40f, out Vector3 ground, out _))
					continue;
				Vector3 corridor = ground - transform.position;
				corridor.y = 0f;
				float length = corridor.magnitude;
				if (length < 2.5f || length > 7f)
					continue;
				RaycastHit[] pathHits = Physics.SphereCastAll(transform.position + Vector3.up,
					0.3f, corridor.normalized, length,
					RayMasks.BLOCK_COLLISION, QueryTriggerInteraction.Ignore);
				bool blocked = false;
				foreach (RaycastHit hit in pathHits)
				{
					Collider collider = hit.collider;
					if (collider == null || collider.transform == transform
						|| collider.transform.IsChildOf(transform)
						|| collider.GetComponentInParent<Player>() != null
						|| collider.GetComponentInParent<MobileNPCHumanoidVitals>() != null)
						continue;
					if (hit.distance < length - 0.65f)
					{
						blocked = true;
						break;
					}
				}
				if (blocked)
					continue;
				Vector3 eye = approximateClue + Vector3.up * 1.35f;
				Vector3 hideAt = ground + Vector3.up * 1.0f;
				Vector3 coverVector = hideAt - eye;
				if (coverVector.sqrMagnitude < 0.1f)
					continue;
				bool covered = false;
				RaycastHit[] coverHits = Physics.RaycastAll(eye, coverVector.normalized,
					coverVector.magnitude, RayMasks.BLOCK_COLLISION,
					QueryTriggerInteraction.Ignore);
				foreach (RaycastHit hit in coverHits)
				{
					Collider collider = hit.collider;
					if (collider == null || collider.GetComponentInParent<Player>() != null
						|| collider.GetComponentInParent<MobileNPCHumanoidVitals>() != null)
						continue;
					if (hit.distance < coverVector.magnitude - 0.6f
						&& Vector3.Angle(hit.normal, Vector3.up) > 45f)
					{
						covered = true;
						break;
					}
				}
				if (covered && tactics.TryStartFlank(ground, Time.time))
				{
					PublishDecisionIfChanged();
					return true;
				}
			}
			return false;
		}

		private static bool IsFiniteSquadPoint(Vector3 value)
		{
			return !float.IsNaN(value.x) && !float.IsInfinity(value.x)
				&& !float.IsNaN(value.y) && !float.IsInfinity(value.y)
				&& !float.IsNaN(value.z) && !float.IsInfinity(value.z);
		}

		/// <summary>Update server-authoritative health without implying a new damage event.</summary>
		public void ReportHealth(float currentHealth, float maximumHealth)
		{
			if (!CanAcceptServerInput)
			{
				return;
			}

			tactics.ReportHealth(currentHealth, maximumHealth);
			PublishDecisionIfChanged();
		}

		/// <summary>Call only after server damage handling has updated health.</summary>
		public void ReportDamage(float currentHealth, float maximumHealth)
		{
			if (!CanAcceptServerInput)
			{
				return;
			}

			tactics.ReportDamage(currentHealth, maximumHealth, Time.time);
			CancelAmbush();
			PublishDecisionIfChanged();
		}

		/// <summary>Call when server perception detects incoming gunfire without a known source.</summary>
		public void ReportIncomingFire()
		{
			ReportIncomingFire(transform.position, null);
		}

		/// <summary>
		/// Reacts to a gunshot stimulus: suppresses aim, investigates the shooter's last
		/// known position, and attempts to move behind nearby geometry instead of standing exposed.
		/// </summary>
		public void ReportIncomingFire(Vector3 threatPosition, Transform threatTransform)
		{
			if (!CanAcceptServerInput)
				return;

			// Identified shooter evidence may update player knowledge, but a
			// source-less gunshot does not magically identify the player.
			Player shooter = threatTransform != null ? threatTransform.GetComponent<Player>() : null;
			if (shooter == null && threatTransform != null)
				shooter = threatTransform.GetComponentInParent<Player>();
			if (shooter != null)
				playerKnowledge.ObserveSound(threatPosition, 0.8f, Time.time);

			listenUntil = 0f;
			CancelAmbush();
			if (tactics.CurrentGoal == MobileNPCTactics.Goal.Regroup)
				tactics.ClearGoal();
			tactics.ReportIncomingFire(Time.time);
			// Keep a valid cover/retreat destination long enough to travel toward it.
			// Repeated nearby gunshots previously reset the target every frame/shot.
			bool alreadyDefending = tactics.CurrentGoal == MobileNPCTactics.Goal.SeekCover
				|| tactics.CurrentGoal == MobileNPCTactics.Goal.Retreat;
			Vector3 threatDelta = threatPosition - lastDefensiveThreatPosition;
			threatDelta.y = 0f;
			bool keepDefense = alreadyDefending && tactics.HasTacticalDestination
				&& Time.time < nextDefensiveReplanAt && threatDelta.sqrMagnitude < 100f;
			MobileNPCHumanoidAim aim = GetComponent<MobileNPCHumanoidAim>();
			if (aim != null)
				aim.ReportSuppression();

			// Preserve an already-visible combat target; otherwise search the gunshot source.
			if (brain.CurrentState != MobileNPCBrain.State.Pursuing || brain.Target == null)
				brain.ReportNoise(threatPosition, Time.time, 25f);

			// An active cover route normally survives repeated gunshots.
			// A NEW critical injury is different: it may require abandoning
			// that cover for a genuine retreat. Do not short-circuit the
			// defensive priority selector in this emergency.
			MobileNPCHumanoidVitals currentVitals =
				GetComponent<MobileNPCHumanoidVitals>();
			bool criticallyWounded = currentVitals != null
				&& currentVitals.HealthFraction <=
					(MobileNPCSettings.CombatMode ? 0.09f : 0.15f);
			if (keepDefense && !criticallyWounded)
			{
				PublishDecisionIfChanged();
				return;
			}

			lastDefensiveThreatPosition = threatPosition;
			nextDefensiveReplanAt = Time.time + 2.5f;
			Vector3? coverPoint = TryFindNearbyCoverPoint(threatPosition);
			// Hearsay alone never permits retaliation. Actual current server
			// perception must confirm THIS attacker before choosing to fight.
			MobileNPCHumanoidPerception eyes = GetComponent<MobileNPCHumanoidPerception>();
			bool visuallyConfirmed = eyes != null && threatTransform != null
				&& (eyes.VisiblePlayer != null && threatTransform.IsChildOf(eyes.VisiblePlayer.transform)
					|| eyes.VisibleNPC != null && threatTransform.IsChildOf(eyes.VisibleNPC.transform)
					|| eyes.VisibleZombie != null && threatTransform.IsChildOf(eyes.VisibleZombie.transform));
			MobileNPCHumanoidRangedCombat weapon = GetComponent<MobileNPCHumanoidRangedCombat>();
			bool canReturnFire = visuallyConfirmed
				&& weapon != null && weapon.SelectedGunAsset != null && weapon.RoundsRemaining > 0;
			if (tactics.TryChooseDefensiveGoal(transform.position, coverPoint, threatPosition, Time.time, canReturnFire)
				&& tactics.CurrentGoal == MobileNPCTactics.Goal.Retreat && !tactics.HasTacticalDestination)
			{
				Vector3 away = transform.position - threatPosition;
				away.y = 0f;
				// First choice: a NavMesh-validated retreat point (reachable,
				// preferably hidden from the threat). See MobileNPCNavMeshService.
				if (MobileNPCNavMeshService.TryFindRetreatPoint(transform.position,
					threatPosition, out Vector3 navRetreat))
				{
					tactics.ReportValidatedRetreatPoint(navRetreat, Time.time);
					Debug.Log("[MobileNPCRetreat] NavMesh retreat for " + name
						+ " to " + navRetreat + " (threat at " + threatPosition + ").", this);
				}
				else if (away.sqrMagnitude > 0.01f)
				{
					Vector3 candidate = transform.position + away.normalized * 9f;
					// Matching floor height is not proof of a traversable route:
					// a wall can separate two equally high positions. Require
					// the existing motor's physical reachability verification for
					// every retreat destination, not only elevated ones.
					MobileNPCHumanoidMotor retreatMotor = GetComponent<MobileNPCHumanoidMotor>();
					if (retreatMotor != null
						&& MobileNPCSpawnService.TryFindSafeGroundPosition(candidate, 1.2f, 1.0f,
							(RayMasks.BLOCK_COLLISION | RayMasks.GROUND2), 60f, out Vector3 safeRetreat, out _)
						&& retreatMotor.CanReachNearbyCoverServer(safeRetreat))
					{
						tactics.ReportValidatedRetreatPoint(safeRetreat, Time.time);
					}
					else
					{
						Debug.Log("[MobileNPCRetreat] No reachable retreat point for " + name
							+ " (navmesh ready=" + MobileNPCNavMeshService.IsReady + ").", this);
						// If the map offers no safe retreat point, avoid blindly charging the shooter.
						brain.ReportNoise(transform.position, Time.time, 4f);
					}
				}
			}
			PublishDecisionIfChanged();
		}

		// Navigation failures are learned per actor, never broadcast as magical
		// global path knowledge. Avoid reselecting the exact failed cover point
		// until the player/NPC had time to change the local situation.
		private Vector3 recentlyUnreachableCover;
		private float recentlyUnreachableCoverUntil;

		/// <summary>
		/// Called only after the motor has genuinely failed several physical
		/// route attempts for the SAME tactical destination. This does not
		/// terminate a live pursuit or invent another reachable route.
		/// </summary>
		public bool ReportTacticalDestinationUnreachableServer(Vector3 failedPoint)
		{
			if (!CanAcceptServerInput || tactics == null || !tactics.HasTacticalDestination
				|| (tactics.CurrentGoal != MobileNPCTactics.Goal.SeekCover
					&& tactics.CurrentGoal != MobileNPCTactics.Goal.Flank
					&& tactics.CurrentGoal != MobileNPCTactics.Goal.Loot
					&& tactics.CurrentGoal != MobileNPCTactics.Goal.Investigate
					&& tactics.CurrentGoal != MobileNPCTactics.Goal.Reinforce)
				|| (tactics.TacticalDestination - failedPoint).sqrMagnitude > 4f)
				return false;
			if (tactics.CurrentGoal == MobileNPCTactics.Goal.Flank)
			{
				MobileNPCAdaptiveMemory memory = GetComponent<MobileNPCAdaptiveMemory>();
				if (memory != null && !flankArrivalRecorded)
					memory.RecordOwnOutcomeServer(
						MobileNPCAdaptiveMemory.ExperienceKind.FlankAccess,
						tactics.TacticalDestination, false);
			}
			if (tactics.CurrentGoal == MobileNPCTactics.Goal.SeekCover)
			{
				MobileNPCAdaptiveMemory memory = GetComponent<MobileNPCAdaptiveMemory>();
				if (memory != null)
					memory.RecordOwnOutcomeServer(
						MobileNPCAdaptiveMemory.ExperienceKind.CoverAccess,
						tactics.TacticalDestination, false);
			}
			// Unreachable optional errands should end rather than steer
			// into the same post/house indefinitely. Only tactical cover
			// and flank need the specialized short-lived cover blacklist.
			if (tactics.CurrentGoal == MobileNPCTactics.Goal.SeekCover
				|| tactics.CurrentGoal == MobileNPCTactics.Goal.Flank)
			{
				recentlyUnreachableCover = tactics.TacticalDestination;
				recentlyUnreachableCoverUntil = Time.time + 14f;
			}
			tactics.ClearGoal();
			PublishDecisionIfChanged();
			return true;
		}

		/// <summary>
		/// The motor has already spent several physically verified attempts
		/// on this noncombat clue or impossible return point. A failed route
		/// cannot be marked "arrived", and must not lock the brain forever in
		/// Investigating/Returning without a traversable destination.
		/// Tactical priorities, live enemies and companions are NOT cancelled.
		/// </summary>
		public bool ReportNonCombatNavigationExhaustedServer(Vector3 inaccessiblePoint)
		{
			if (!CanAcceptServerInput || brain == null || tactics == null
				|| tactics.CurrentGoal != MobileNPCTactics.Goal.None
				|| brain.Target != null || !brain.HasDestination
				|| (brain.CurrentState != MobileNPCBrain.State.Investigating
					&& brain.CurrentState != MobileNPCBrain.State.Returning)
				|| (brain.Destination - inaccessiblePoint).sqrMagnitude > 4f)
				return false;

			// Abort just the impossible sensory/return task. This does not
			// claim that the sound source was seen, or that the NPC went home.
			// Future firsthand evidence can legitimately start a NEW search.
			MobileNPCEncounterDirector.ReleaseOptionalEvidenceSearchServer(this);
			brain.Reset();
			investigatingPlayerClue = false;
			investigatingFootstepOnly = false;
			listenUntil = 0f;
			playerKnowledge.Clear();
			CancelAmbush();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
			Debug.Log("[MobileNPCNavigation] Exhausted blocked noncombat goal for "
				+ name + " at " + inaccessiblePoint + "; resumed Idle without teleport.", this);
#endif
			PublishDecisionIfChanged();
			return true;
		}

		private Vector3? TryFindNearbyCoverPoint(Vector3 threatPosition)
		{
			Vector3 away = transform.position - threatPosition;
			away.y = 0f;
			if (away.sqrMagnitude < 0.01f)
				away = -transform.forward;
			away.Normalize();

			// Sample a compact fan behind and to either side of the NPC. A candidate is
			// accepted only when safe ground exists and world geometry blocks the threat ray.
			float[] angles = { -70f, -40f, -20f, 0f, 20f, 40f, 70f };
			float[] distances = { 4f, 7f, 10f };
			MobileNPCAdaptiveMemory memory = GetComponent<MobileNPCAdaptiveMemory>();
			MobileNPCSpatialMemory sensed = GetComponent<MobileNPCSpatialMemory>();
			// Contextual epsilon-greedy cover selection over physically validated
			// candidates. Individual first-hand/overheard successes influence score;
			// a small chance to explore prevents permanently avoiding an old failure.
			const int maxCheckedCoverCandidates = 10;
			// Complex corner routes cost a bounded 9x9 A* per candidate.
			// Only test up to three per defensive decision; otherwise this
			// would cause a CPU spike during a 40-NPC urban firefight.
			const int maxComplexCornerCoverChecks = 3;
			int complexCornerCoverChecks = 0;
			MobileNPCHumanoidMotor motor = GetComponent<MobileNPCHumanoidMotor>();
			const float explorationProbability = 0.12f;
			int checkedCoverCandidates = 0;
			float bestCoverScore = float.NegativeInfinity;
			Vector3? bestCover = null;
			Vector3? explorationCover = null;
			for (int d = 0; d < distances.Length; ++d)
			{
				for (int a = 0; a < angles.Length; ++a)
				{
					Vector3 direction = Quaternion.AngleAxis(angles[a], Vector3.up) * away;
					Vector3 rawCandidate = transform.position + direction * distances[d];
					// Defensive points must be local accessible FLOOR, not an
					// upstairs room or roof acquired from a 12m vertical ray.
					if (!MobileNPCSpawnService.TryFindSafeGroundPosition(rawCandidate,
						1.2f, 1.0f, (RayMasks.BLOCK_COLLISION | RayMasks.GROUND2), 60f,
						out Vector3 candidate, out _))
						continue;
					// A nearby elevation change can still be accessible by
					// vanilla stepping, but nontrivial rises need a verified path.
					float coverRise = Mathf.Abs(candidate.y - transform.position.y);
					if (coverRise > 0.55f)
					{
						if (motor == null || complexCornerCoverChecks >= maxComplexCornerCoverChecks
							|| !motor.CanReachNearbyCoverServer(candidate))
							continue;
						++complexCornerCoverChecks;
					}
					if (Time.time < recentlyUnreachableCoverUntil
						&& (candidate - recentlyUnreachableCover).sqrMagnitude < 9f)
						continue;

					Vector3 rayOrigin = threatPosition + Vector3.up * 1.4f;
					Vector3 rayTarget = candidate + Vector3.up * 1.0f;
					Vector3 rayOffset = rayTarget - rayOrigin;
					if (rayOffset.sqrMagnitude < 0.1f)
						continue;

					// The shooter-to-cover ray may first hit the shooter's own
					// collider. Inspect the full segment and accept only actual world
					// geometry, not either participant's body.
					RaycastHit[] hits = Physics.RaycastAll(rayOrigin, rayOffset.normalized,
						rayOffset.magnitude, ~0, QueryTriggerInteraction.Ignore);
					bool protectedByWorld = false;
					for (int h = 0; h < hits.Length; ++h)
					{
						Collider obstruction = hits[h].collider;
						if (obstruction == null || obstruction.transform == transform
							|| obstruction.transform.IsChildOf(transform))
							continue;
						if (obstruction.GetComponentInParent<Player>() != null
							|| obstruction.GetComponentInParent<MobileNPCHumanoidVitals>() != null
							|| obstruction.GetComponentInParent<Zombie>() != null)
							continue;
						if (hits[h].distance < rayOffset.magnitude - 0.75f
							&& Vector3.Angle(hits[h].normal, Vector3.up) > 50f)
						{
							protectedByWorld = true;
							break;
						}
					}
					if (!protectedByWorld || (candidate - transform.position).sqrMagnitude <= 1f)
						continue;

					// A covered point is useless if a wall blocks the route to it.
					// Check a chest-height corridor; the motor still performs actual
					// navigation and local obstacle avoidance during movement.
					Vector3 approach = candidate - transform.position;
					approach.y = 0f;
					if (approach.sqrMagnitude < 0.5f)
						continue;
					Vector3 routeOrigin = transform.position + Vector3.up * 1f;
					RaycastHit[] approachHits = Physics.SphereCastAll(routeOrigin, 0.25f,
						approach.normalized, approach.magnitude, ~0, QueryTriggerInteraction.Ignore);
					bool blockedApproach = false;
					for (int h = 0; h < approachHits.Length; ++h)
					{
						Collider obstruction = approachHits[h].collider;
						if (obstruction == null || obstruction.transform == transform
							|| obstruction.transform.IsChildOf(transform))
							continue;
						if (obstruction.GetComponentInParent<Player>() != null
							|| obstruction.GetComponentInParent<MobileNPCHumanoidVitals>() != null
							|| obstruction.GetComponentInParent<Zombie>() != null)
							continue;
						if (approachHits[h].distance < approach.magnitude - 0.5f)
						{
							blockedApproach = true;
							break;
						}
					}
					// In urban spaces the best covered place is often *around*
					// a corner, with a wall blocking the direct corridor. A raw
					// straight-line SphereCast would reject all such valid cover.
					// Request a side-effect-free bounded local A* probe only for a
					// few blocked candidates; never accept an unreachable endpoint.
					bool verifiedCornerRoute = false;
					if (blockedApproach && motor != null
						&& complexCornerCoverChecks < maxComplexCornerCoverChecks)
					{
						++complexCornerCoverChecks;
						verifiedCornerRoute = motor.CanReachNearbyCoverServer(candidate);
					}
					if (!blockedApproach || verifiedCornerRoute)
					{
						// Every cover still needs world shielding, genuine ground
						// and a direct physical corridor OR verified local route.
						// Individual success/failure history then biases its score.
						float learnedScore = memory != null
							? memory.GetCoverAccessAdjustment(candidate) : 0f;
						// Sensory memory is a preference, not an authority:
						// keep the ground, shielding and reachable-path proof above.
						bool lastObservedBlocked;
						if (sensed != null &&
							sensed.TryGetRecentObservation(candidate, out lastObservedBlocked))
							learnedScore += lastObservedBlocked ? -4f : 1.25f;
						float distanceCost = (candidate - transform.position).magnitude * 0.5f;
						float score = learnedScore - distanceCost;
						if (score > bestCoverScore)
						{
							bestCoverScore = score;
							bestCover = candidate;
						}
						// Reservoir-sampled exploratory option: no List allocations,
						// unbiased among the bounded set of verified candidates.
						++checkedCoverCandidates;
						if (UnityEngine.Random.Range(0, checkedCoverCandidates) == 0)
							explorationCover = candidate;
						if (checkedCoverCandidates >= maxCheckedCoverCandidates)
							break;
					}
				}
				if (checkedCoverCandidates >= maxCheckedCoverCandidates)
					break;
			}
			return explorationCover.HasValue && UnityEngine.Random.value < explorationProbability
				? explorationCover : bestCover;
		}

		/// <summary>
		/// Chooses a defensive goal. Cover must already be checked for reachability and
		/// protection by the host. If retreat is selected, submit a validated safe point.
		/// </summary>
		public bool TryChooseDefensiveGoal(Vector3? validatedCoverPoint, Vector3 threatPosition)
		{
			if (!CanAcceptServerInput)
			{
				return false;
			}

			bool selected = tactics.TryChooseDefensiveGoal(transform.position, validatedCoverPoint, threatPosition, Time.time);
			PublishDecisionIfChanged();
			return selected;
		}

		/// <summary>Opportunistic cover for a reload against a currently
		/// observed threat. The caller establishes visibility; the normal
		/// cover finder verifies solid occlusion and a real approach route.
		/// Without viable cover this simply returns false.</summary>
		public bool TrySeekReloadCoverServer(Vector3 observedThreatPosition)
		{
			if (!CanAcceptServerInput || tactics.CurrentGoal != MobileNPCTactics.Goal.None)
				return false;
			Vector3? verified = TryFindNearbyCoverPoint(observedThreatPosition);
			if (!verified.HasValue
				|| (verified.Value - transform.position).sqrMagnitude < 2.25f)
				return false;
			bool selected = tactics.TryStartReloadCover(verified.Value, Time.time);
			if (selected)
				PublishDecisionIfChanged();
			return selected;
		}

		/// <summary>
		/// Starts a flank only after the caller validates safe ground, line of fire,
		/// and a meaningful displacement from the current position.
		/// </summary>
		public bool TryStartFlank(Vector3 validatedPosition)
		{
			if (!CanAcceptServerInput
				|| float.IsNaN(validatedPosition.x) || float.IsInfinity(validatedPosition.x)
				|| float.IsNaN(validatedPosition.y) || float.IsInfinity(validatedPosition.y)
				|| float.IsNaN(validatedPosition.z) || float.IsInfinity(validatedPosition.z)
				|| (validatedPosition - transform.position).sqrMagnitude < 9f)
				return false;

			bool selected = tactics.TryStartFlank(validatedPosition, Time.time);
			PublishDecisionIfChanged();
			return selected;
		}

		/// <summary>
		/// Exceptional SHORT raised flank: a nearby crate is NOT a normal
		/// navigable floor. Accept ONLY a fresh motor-validated ballistic
		/// landing while an actual target is confirmed and the NPC is still
		/// able to choose a flank. Never accept a guessed higher vantage.
		/// </summary>
		public bool TryStartObservedElevatedFlankServer(Vector3 verifiedLanding)
		{
			if (!CanAcceptServerInput || brain == null || brain.Target == null
				|| brain.CurrentState != MobileNPCBrain.State.Pursuing
				|| tactics == null || tactics.CurrentGoal != MobileNPCTactics.Goal.None
				|| float.IsNaN(verifiedLanding.x) || float.IsInfinity(verifiedLanding.x)
				|| float.IsNaN(verifiedLanding.y) || float.IsInfinity(verifiedLanding.y)
				|| float.IsNaN(verifiedLanding.z) || float.IsInfinity(verifiedLanding.z)
				|| verifiedLanding.y - transform.position.y < 0.40f
				|| verifiedLanding.y - transform.position.y > 1.10f
				|| (verifiedLanding - transform.position).sqrMagnitude > 8f)
				return false;
			MobileNPCHumanoidMotor motor = GetComponent<MobileNPCHumanoidMotor>();
			if (motor == null || !motor.HasValidatedRecentElevatedTacticalGoalServer(
				verifiedLanding))
				return false;

			bool selected = tactics.TryStartFlank(verifiedLanding, Time.time);
			PublishDecisionIfChanged();
			return selected;
		}

		private float nextHealingCoverRequestAt;
		private bool lastHealingCoverRequestFound;

		/// <summary>
		/// 2026-12-19 (pedido do Pedro: "nao busca cover para se curar").
		/// Pode tratar agora? Sim se nao ha inimigo, ou se o inimigo NAO tem
		/// linha de visao ate o NPC e ele ja chegou onde ia. Senao pede um
		/// ponto escondido no NavMesh e responde "ainda nao"; o NPC corre ate
		/// la (gait Sprint de recuo) e so entao comeca a se curar.
		/// Com vida critica e nenhum esconderijo encontrado, cura onde esta.
		/// </summary>
		public bool IsSafeToTreatServer(bool critical)
		{
			Transform threat = Target;
			if (threat == null || tactics == null)
				return true;
			Vector3 chest = transform.position + Vector3.up * 1.3f;
			bool exposed = !Physics.Linecast(threat.position + Vector3.up * 1.5f, chest,
				RayMasks.BLOCK_SENTRY, QueryTriggerInteraction.Ignore);
			bool stillMoving = (tactics.CurrentGoal == MobileNPCTactics.Goal.Retreat
					|| tactics.CurrentGoal == MobileNPCTactics.Goal.SeekCover)
				&& tactics.HasTacticalDestination
				&& (tactics.TacticalDestination - transform.position).sqrMagnitude > 2.25f;
			if (!exposed && !stillMoving)
				return true;
			if (Time.time >= nextHealingCoverRequestAt)
			{
				nextHealingCoverRequestAt = Time.time + 2f;
				lastHealingCoverRequestFound = false;
				if (CanAcceptServerInput
					&& MobileNPCNavMeshService.TryFindRetreatPoint(transform.position,
						threat.position, out Vector3 hidden)
					&& tactics.TryStartHealingWithdrawal(hidden, Time.time))
				{
					lastHealingCoverRequestFound = true;
					PublishDecisionIfChanged();
					Debug.Log("[MobileNPCMedical] " + name + " is wounded and exposed: "
						+ "moving to cover at " + hidden + " before treating.", this);
				}
			}
			return critical && !lastHealingCoverRequestFound && !stillMoving;
		}

		public void ReportValidatedRetreatPoint(Vector3 safePoint)
		{
			if (!CanAcceptServerInput)
			{
				return;
			}

			tactics.ReportValidatedRetreatPoint(safePoint, Time.time);
			PublishDecisionIfChanged();
		}

		/// <summary>
		/// Retreat from a FIRSTHAND nearby zombie threat, even when an NPC
		/// currently has no group/armed target. This shares the existing
		/// tactical retreat goal: all physical walking remains in the motor.
		/// The caller may only pass a personally sensed short-lived position.
		/// </summary>
		public bool TryStartLocalZombieWithdrawalServer(Vector3 observedDanger,
			MobileNPCZombieRiskAssessment risk)
		{
			if (!CanAcceptServerInput || risk == null || tactics == null
				|| tactics.CurrentGoal == MobileNPCTactics.Goal.Retreat
				|| tactics.CurrentGoal == MobileNPCTactics.Goal.SeekCover
				|| !Level.checkSafeIncludingClipVolumes(observedDanger)
				|| (observedDanger - transform.position).sqrMagnitude > 18f * 18f)
				return false;

			MobileNPCHumanoidMotor motor = GetComponent<MobileNPCHumanoidMotor>();
			if (motor == null)
				return false;
			float hereRisk = risk.GetKnownRiskAtServer(transform.position);
			Vector3 away = transform.position - observedDanger;
			away.y = 0f;
			if (away.sqrMagnitude < 0.01f)
				away = -transform.forward;
			away.Normalize();

			Vector3 best = Vector3.zero;
			float bestScore = float.PositiveInfinity;
			// The physical exact-route validator only accepts targets
			// within sqrt(42) = 6.48m. The previous 7m retreat
			// proposal was ALWAYS rejected before a plan could start.
			// Sample two close rings and several safe side bearings.
			for (int ring = 0; ring < 2; ++ring)
			{
				float distance = ring == 0 ? 4.2f : 5.6f;
				for (int i = -2; i <= 2; ++i)
				{
					Vector3 direction = Quaternion.AngleAxis(i * 28f, Vector3.up) * away;
					Vector3 estimate = transform.position + direction * distance;
					if (!MobileNPCSpawnService.TryFindSafeGroundPosition(estimate,
						1.5f, 1.5f, RayMasks.BLOCK_COLLISION | RayMasks.GROUND2,
						55f, out Vector3 ground, out Collider support, out _)
						|| support == null
						|| Mathf.Abs(ground.y - transform.position.y) > 0.75f
						|| risk.GetKnownRiskAtServer(ground) > hereRisk * 0.78f
						|| !motor.CanReachNearbyCoverServer(ground))
						continue;
					float score = risk.GetKnownRiskAtServer(ground)
						+ Vector3.Distance(ground, transform.position) * 0.015f;
					if (score < bestScore)
					{
						bestScore = score;
						best = ground;
					}
				}
			}
			if (bestScore == float.PositiveInfinity
				|| !tactics.TryStartValidatedSquadWithdrawal(best, Time.time))
				return false;
			CancelAmbush();
			PublishDecisionIfChanged();
			return true;
		}

		/// <summary>
		/// Bounded withdrawal when this NPC heard an ally fall AND personally
		/// sees the same enemy it was already fighting. Does not import
		/// anyone's target Transform, teleport, or skip motor path checks.
		/// Reuses the existing RETREAT goal/death/loot integration.
		/// </summary>
		public bool TryStartCautiousSquadWithdrawalServer()
		{
			if (!CanAcceptServerInput || brain.Target == null
				|| brain.CurrentState != MobileNPCBrain.State.Pursuing
				|| tactics.CurrentGoal == MobileNPCTactics.Goal.SeekCover
				|| tactics.CurrentGoal == MobileNPCTactics.Goal.Retreat)
				return false;
			MobileNPCHumanoidPerception eyes = GetComponent<MobileNPCHumanoidPerception>();
			Transform target = brain.Target;
			bool seen = eyes != null
				&& (eyes.VisiblePlayer != null
					&& (target == eyes.VisiblePlayer.transform
						|| target.IsChildOf(eyes.VisiblePlayer.transform))
					|| eyes.VisibleNPC != null
					&& (target == eyes.VisibleNPC.transform
						|| target.IsChildOf(eyes.VisibleNPC.transform))
					|| eyes.VisibleZombie != null
					&& (target == eyes.VisibleZombie.transform
						|| target.IsChildOf(eyes.VisibleZombie.transform)));
			if (!seen)
				return false;
			Vector3 threatPosition = target.position; // fresh personal vision ONLY
			MobileNPCHumanoidMotor movement = GetComponent<MobileNPCHumanoidMotor>();
			if (movement == null)
				return false;

			// Native cover survey already verifies geometry and reachability.
			Vector3? nearbyCover = TryFindNearbyCoverPoint(threatPosition);
			if (nearbyCover.HasValue
				&& (nearbyCover.Value - transform.position).sqrMagnitude > 9f
				&& movement.CanReachNearbyCoverServer(nearbyCover.Value)
				&& tactics.TryStartValidatedSquadWithdrawal(nearbyCover.Value, Time.time))
			{
				PublishDecisionIfChanged();
				return true;
			}

			Vector3 away = transform.position - threatPosition;
			away.y = 0f;
			if (away.sqrMagnitude < 0.1f)
				return false;
			away.Normalize();
			for (int i = 0; i < 3; ++i)
			{
				Vector3 direction = Quaternion.AngleAxis((i - 1) * 32f,
					Vector3.up) * away;
				Vector3 estimate = transform.position + direction * (7f + i);
				if (!MobileNPCSpawnService.TryFindSafeGroundPosition(estimate,
					1.0f, 1.5f, RayMasks.BLOCK_COLLISION | RayMasks.GROUND2,
					60f, out Vector3 verified, out Collider support, out _)
					|| support == null
					|| support.GetComponentInParent<InteractableStorage>() != null
					|| support.GetComponentInParent<MobileNPCHumanoidVitals>() != null
					|| support.GetComponentInParent<Player>() != null
					|| Mathf.Abs(verified.y - transform.position.y) > 0.65f
					|| !movement.CanReachNearbyCoverServer(verified))
					continue;
				if (!tactics.TryStartValidatedSquadWithdrawal(verified, Time.time))
					return false;
				PublishDecisionIfChanged();
				return true;
			}
			return false;
		}

		/// <summary>
		/// Starts moving toward a loot item only when the host has validated that item
		/// and confirmed inventory capacity. Actual pickup is a separate server action.
		/// </summary>
		public bool TryStartLoot(Vector3 itemPosition)
		{
			// Item access, including a proposed elevated shelf, cannot
			// displace a genuinely identified live enemy or an ambush.
			if (!CanAcceptServerInput || brain == null || brain.Target != null
				|| brain.CurrentState == MobileNPCBrain.State.Pursuing
				|| IsAmbushPreparing
				|| !tactics.TryStartLoot(itemPosition, Time.time))
			{
				return false;
			}

			PublishDecisionIfChanged();
			return true;
		}

		/// <summary>Travel to a personally remembered supply site only while safe/idle.
		/// This is an intent to investigate, not confirmation of any new loot.</summary>
		public bool TryStartRememberedSupplySearch(Vector3 validatedPlace)
		{
			if (!CanAcceptServerInput || brain.Target != null
				|| brain.CurrentState != MobileNPCBrain.State.Idle
				|| (float.IsNaN(validatedPlace.x) || float.IsInfinity(validatedPlace.x)
				|| float.IsNaN(validatedPlace.y) || float.IsInfinity(validatedPlace.y)
				|| float.IsNaN(validatedPlace.z) || float.IsInfinity(validatedPlace.z)
				|| !Level.checkSafeIncludingClipVolumes(validatedPlace))
				|| !tactics.TryStartSupplySearch(validatedPlace, Time.time))
				return false;
			PublishDecisionIfChanged();
			return true;
		}

		/// <summary>
		/// Move toward a validated APPROXIMATE wounded ally rendezvous, never
		/// toward an enemy target. Normal motor/pathfinder performs movement;
		/// visual perception must discover any hostile again for actual combat.
		/// </summary>
		public bool TryStartRadioReinforcementServer(Vector3 safeRendezvous)
		{
			if (!CanAcceptServerInput || brain.Target != null
				|| brain.CurrentState != MobileNPCBrain.State.Idle
				|| tactics.CurrentGoal != MobileNPCTactics.Goal.None
				|| !IsFiniteSquadPoint(safeRendezvous)
				|| !Level.checkSafeIncludingClipVolumes(safeRendezvous)
				|| !tactics.TryStartRadioReinforcement(safeRendezvous, Time.time))
				return false;
			PublishDecisionIfChanged();
			return true;
		}

		public void ReportDestinationReached()
		{
			if (!CanAcceptServerInput)
			{
				return;
			}

			if (tactics.CurrentGoal == MobileNPCTactics.Goal.SeekCover)
			{
				MobileNPCAdaptiveMemory memory = GetComponent<MobileNPCAdaptiveMemory>();
				if (memory != null && tactics.HasTacticalDestination)
					memory.RecordOwnOutcomeServer(MobileNPCAdaptiveMemory.ExperienceKind.CoverAccess,
						tactics.TacticalDestination, true);
			}
			if (tactics.CurrentGoal == MobileNPCTactics.Goal.Retreat
				&& tactics.HasTacticalDestination)
			{
				// A reached escape point is a temporary safe position, not a
				// signal to instantly abandon defense and charge back at the attacker.
				// Let the existing goal deadline release the commitment.
				return;
			}
			if (tactics.CurrentGoal == MobileNPCTactics.Goal.Flank)
			{
				if (!flankArrivalRecorded && tactics.HasTacticalDestination)
				{
					flankArrivalRecorded = true;
					MobileNPCAdaptiveMemory memory = GetComponent<MobileNPCAdaptiveMemory>();
					if (memory != null)
						memory.RecordOwnOutcomeServer(
							MobileNPCAdaptiveMemory.ExperienceKind.FlankAccess,
							tactics.TacticalDestination, true);
				}
				// Keep the NPC at its alternate firing position for the bounded flank
				// window instead of immediately resuming direct pursuit and crowding the player.
				return;
			}
			if (tactics.CurrentGoal != MobileNPCTactics.Goal.None)
			{
				bool finishedStalk = tactics.CurrentGoal == MobileNPCTactics.Goal.Stalk;
				tactics.ReportGoalReached();
				if (finishedStalk)
				{
					// Ambush opportunity expires without visual confirmation.
					// Never fire at the remembered position itself.
					ambushArmedUntil = Time.time + 5f;
					ambushTarget = null;
					ambushMethod = AmbushMethod.None;
					ambushMethodExpiresAt = 0f;
					listenUntil = Time.time + 1.5f;
					listeningClue = brain.Destination;
				}
			}
			else
			{
				brain.ReportDestinationReached();
				if (brain.CurrentState == MobileNPCBrain.State.Investigating)
					ValidateInvestigationSweepServer();
				if (investigatingPlayerClue)
					TryUsePlayerKnowledgeHint();
			}

			PublishDecisionIfChanged();
		}

		/// <summary>
		/// The sensory brain proposes local SEARCH hypotheses, not routes.
		/// Previously its spiral could point through a wall, onto a rooftop
		/// or over a courtyard gap and repeatedly jam the motor. Keep only
		/// personally visited/physically reachable same-floor search probes.
		/// At most three bounded route validations per reached sensory clue,
		/// never per frame or during ordinary idle roaming.
		/// </summary>
		private static bool IsKnownBlockedInvestigationPoint(
			MobileNPCSpatialMemory memory, Vector3 point)
		{
			bool blocked;
			return memory != null && memory.TryGetRecentObservation(point, out blocked)
				&& blocked;
		}

		private void ValidateInvestigationSweepServer()
		{
			MobileNPCHumanoidMotor motor = GetComponent<MobileNPCHumanoidMotor>();
			if (motor == null)
				return;
			MobileNPCSpatialMemory spatial = GetComponent<MobileNPCSpatialMemory>();
			for (int attempt = 0; attempt < 3
				&& brain.CurrentState == MobileNPCBrain.State.Investigating; ++attempt)
			{
				Vector3 proposed = brain.Destination;
				if (MobileNPCSpawnService.TryFindSafeGroundPosition(proposed,
					0.85f, 1.15f, (RayMasks.BLOCK_COLLISION | RayMasks.GROUND2),
					60f, out Vector3 confirmed, out Collider support, out _)
					&& support != null
					&& support.GetComponentInParent<Player>() == null
					&& support.GetComponentInParent<Zombie>() == null
					&& support.GetComponentInParent<MobileNPCHumanoidVitals>() == null
					&& Mathf.Abs(confirmed.y - transform.position.y) <= 0.55f
					// A recently observed occupied destination is a bad
					// investigation waypoint even if its ground is valid.
					&& !IsKnownBlockedInvestigationPoint(spatial, confirmed)
					&& motor.CanReachNearbyCoverServer(confirmed)
					&& brain.TrySetInvestigationHint(confirmed, Time.time))
					return;
				// Skipping an invalid hypothesis is NOT claiming arrival or
				// success. The base brain advances its finite uncertainty
				// search; if all three are blocked it returns home normally.
				brain.ReportDestinationReached();
			}
		}

		public void TickServer(bool targetIsVisible)
		{
			if (!CanAcceptServerInput)
			{
				return;
			}

			if (ambushTarget != null && (!targetIsVisible
				|| (brain.Target != null && brain.Target != ambushTarget)
				|| Time.time >= ambushMethodExpiresAt))
			{
				CancelAmbush();
			}
			else if (ambushTarget != null && Time.time >= ambushAttackUnlockAt)
				ambushAttackUnlockAt = 0f;
			MobileNPCBrain.State previousState = brain.CurrentState;
			Transform previousTarget = brain.Target;
			brain.Tick(Time.time, targetIsVisible);
			// A raid's rally point is a soft noncombat objective. The moment a
			// survivor personally acquires a real enemy, ordinary combat,
			// cover and pursuit replace that staging waypoint. Normal mode
			// must likewise cancel a pending Combat-only rally.
			if (tactics.CurrentGoal == MobileNPCTactics.Goal.RaidStaging
				&& (brain.Target != null || !MobileNPCSettings.CombatMode))
				tactics.ClearGoal();
			// When the ordinary brain loses the remembered target, its second
			// advisory layer can propose a nearby search, not reveal live position.
			if (previousState == MobileNPCBrain.State.Investigating
				&& brain.CurrentState != MobileNPCBrain.State.Investigating)
				MobileNPCEncounterDirector.ReleaseOptionalEvidenceSearchServer(this);
			if (previousState == MobileNPCBrain.State.Pursuing
				&& brain.CurrentState == MobileNPCBrain.State.Investigating)
			{
				investigatingPlayerClue = previousTarget != null
					&& previousTarget.GetComponentInParent<Player>() != null;
				if (investigatingPlayerClue)
					TryUsePlayerKnowledgeHint();
			}
			else if (brain.CurrentState != MobileNPCBrain.State.Investigating)
				investigatingPlayerClue = false;

			// A retreat is a movement commitment, not a fixed timer that
			// makes the actor rush back toward the enemy mid-escape. Extend
			// only if its actual remaining distance decreases measurably;
			// blocked routes still time out for the planner to reconsider.
			if (tactics.CurrentGoal == MobileNPCTactics.Goal.Retreat
				&& tactics.HasTacticalDestination)
			{
				Vector3 retreatGoal = tactics.TacticalDestination;
				float remaining = Vector3.Distance(transform.position, retreatGoal);
				if (retreatTrackingStartedAt < 0f
					|| (retreatGoal - trackedRetreatDestination).sqrMagnitude > 0.25f)
				{
					trackedRetreatDestination = retreatGoal;
					retreatTrackingStartedAt = Time.time;
					retreatLastProgressAt = Time.time;
					retreatBestDistance = remaining;
				}
				else if (remaining < retreatBestDistance - 0.35f)
				{
					retreatBestDistance = remaining;
					retreatLastProgressAt = Time.time;
				}
				if (remaining > 1.5f && Time.time - retreatLastProgressAt < 4.5f
					&& Time.time - retreatTrackingStartedAt < 42f)
					tactics.ExtendActiveRetreat(Time.time);
			}
			else
			{
				retreatTrackingStartedAt = -1f;
				retreatBestDistance = float.PositiveInfinity;
			}

			// A flanking route is an actual navigation commitment, not
			// a timer that forces an NPC back into frontal pursuit before
			// it reaches its selected firing lane. Allow a bounded extension
			// only during measurable progress toward the SAME validated point.
			if (tactics.CurrentGoal == MobileNPCTactics.Goal.Flank
				&& tactics.HasTacticalDestination)
			{
				Vector3 flankGoal = tactics.TacticalDestination;
				float remaining = Vector3.Distance(transform.position, flankGoal);
				if (flankTrackingStartedAt < 0f
					|| (flankGoal - trackedFlankDestination).sqrMagnitude > 0.25f)
				{
					trackedFlankDestination = flankGoal;
					flankArrivalRecorded = false;
					flankTrackingStartedAt = Time.time;
					flankLastProgressAt = Time.time;
					flankBestDistance = remaining;
				}
				else if (remaining < flankBestDistance - 0.35f)
				{
					flankBestDistance = remaining;
					flankLastProgressAt = Time.time;
				}
				if (remaining > 1.5f && Time.time - flankLastProgressAt < 4.5f
					&& Time.time - flankTrackingStartedAt < 32f)
					tactics.ExtendActiveFlank(Time.time);
			}
			else
			{
				flankTrackingStartedAt = -1f;
				flankArrivalRecorded = false;
				flankBestDistance = float.PositiveInfinity;
			}

			if (tactics.IsGoalExpired(Time.time))
			{
				// A flank that timed out before physical arrival is an
				// outcome, not evidence that combat itself was lost. Avoid
				// double-counting a successfully reached firing position.
				if (tactics.CurrentGoal == MobileNPCTactics.Goal.Flank
					&& tactics.HasTacticalDestination && !flankArrivalRecorded)
				{
					MobileNPCAdaptiveMemory memory = GetComponent<MobileNPCAdaptiveMemory>();
					if (memory != null)
						memory.RecordOwnOutcomeServer(MobileNPCAdaptiveMemory.ExperienceKind.FlankAccess,
							tactics.TacticalDestination, false);
				}
				// Failure here means the validated cover destination was not reached
				// before its deadline, NOT that cover would have stopped incoming fire.
				if (tactics.CurrentGoal == MobileNPCTactics.Goal.SeekCover && tactics.HasTacticalDestination)
				{
					MobileNPCAdaptiveMemory memory = GetComponent<MobileNPCAdaptiveMemory>();
					if (memory != null)
						memory.RecordOwnOutcomeServer(MobileNPCAdaptiveMemory.ExperienceKind.CoverAccess,
							tactics.TacticalDestination, false);
				}
				tactics.ClearGoal();
			}
			// An active clue is evaluated at a bounded rate and only when no more
			// urgent tactical action or confirmed pursuit is underway.
			if (investigatingPlayerClue && brain.CurrentState == MobileNPCBrain.State.Investigating
				&& tactics.CurrentGoal == MobileNPCTactics.Goal.None
				&& !IsListening && Time.time >= nextStalkPlanAt)
			{
				nextStalkPlanAt = Time.time + 5f;
				TryPlanConcealedApproach();
			}
			PublishDecisionIfChanged();
		}

		/// <summary>
		/// No knowledge of enemies is transferred. A nearby vocal order only
		/// allows this individual to evaluate a fresh safe point beside the
		/// physically present leader. Route and obstacles are checked again.
		/// </summary>
		public bool TryStartSquadRegroupServer(Vector3 leaderPosition)
		{
			if (!CanAcceptServerInput || brain.Target != null
				|| brain.CurrentState != MobileNPCBrain.State.Idle
				|| tactics.CurrentGoal != MobileNPCTactics.Goal.None
				|| !IsFiniteSquadPoint(leaderPosition))
				return false;
			Vector3 offset = transform.position - leaderPosition;
			offset.y = 0f;
			if (offset.sqrMagnitude < 16f || offset.sqrMagnitude > 16f * 16f)
				return false;
			MobileNPCHumanoidMotor movement = GetComponent<MobileNPCHumanoidMotor>();
			if (movement == null)
				return false;
			Vector3 candidate = leaderPosition + offset.normalized * 2.6f;
			if (!MobileNPCSpawnService.TryFindSafeGroundPosition(candidate,
				1.0f, 1.4f, RayMasks.BLOCK_COLLISION | RayMasks.GROUND2, 65f,
				out Vector3 ground, out Collider floor, out _)
				|| floor == null
				|| floor.GetComponentInParent<Player>() != null
				|| floor.GetComponentInParent<MobileNPCHumanoidVitals>() != null
				|| floor.GetComponentInParent<InteractableStorage>() != null
				|| Mathf.Abs(ground.y - transform.position.y) > 0.65f
				|| !movement.CanReachNearbyCoverServer(ground))
				return false;
			bool assigned = tactics.TryStartGroupRegroup(ground, Time.time);
			if (assigned)
				PublishDecisionIfChanged();
			return assigned;
		}

		/// <summary>Raid planning supplies an approximate *staging* location
		/// obtained by physical observation or a nearby spoken leader order.
		/// The existing motor validates the actual route; this cannot aim at a
		/// hidden defender, damage a building or override immediate self-defense.</summary>
		/// <summary>Immediate withdrawal after a real NPC charge is planted.
		/// A route was independently validated by the charge breacher; the
		/// ordinary motor/tactics executes retreat, never a teleport.</summary>
		public bool TryStartChargeWithdrawalServer(Vector3 safePoint)
		{
			if (!CanAcceptServerInput || !MobileNPCSettings.CombatMode
				|| !IsFiniteSquadPoint(safePoint)
				|| tactics.CurrentGoal == MobileNPCTactics.Goal.SeekCover
				|| tactics.CurrentGoal == MobileNPCTactics.Goal.Retreat)
				return false;
			MobileNPCHumanoidMotor move = GetComponent<MobileNPCHumanoidMotor>();
			if (move == null || !move.CanReachNearbyCoverServer(safePoint)
				|| !tactics.TryStartValidatedSquadWithdrawal(safePoint, Time.time))
				return false;
			PublishDecisionIfChanged();
			return true;
		}

		public bool TryStartRaidStagingServer(Vector3 stagingPoint)
		{
			if (!MobileNPCSettings.CombatMode || !CanAcceptServerInput
				|| brain.Target != null || brain.CurrentState != MobileNPCBrain.State.Idle
				|| tactics.CurrentGoal != MobileNPCTactics.Goal.None
				|| !IsFiniteSquadPoint(stagingPoint)
				|| !Level.checkSafeIncludingClipVolumes(stagingPoint))
				return false;
			MobileNPCHumanoidMotor movement = GetComponent<MobileNPCHumanoidMotor>();
			if (movement == null || !movement.CanReachNearbyCoverServer(stagingPoint)
				|| !tactics.TryStartRaidStaging(stagingPoint, Time.time))
				return false;
			PublishDecisionIfChanged();
			return true;
		}

		/// <summary>Updates a companion follow destination without overriding an active combat target.</summary>
		public void SetFollowDestinationServer(Vector3 destination)
		{
			if (!CanAcceptServerInput || brain == null
				|| float.IsNaN(destination.x) || float.IsInfinity(destination.x)
				|| float.IsNaN(destination.y) || float.IsInfinity(destination.y)
				|| float.IsNaN(destination.z) || float.IsInfinity(destination.z)
				|| brain.CurrentState == MobileNPCBrain.State.Pursuing && brain.Target != null)
				return;

			brain.SetFollowDestination(destination);
			PublishDecisionIfChanged();
		}

		/// <summary>Updates the return-home anchor without resetting current combat state.</summary>
		public void SetHomePositionServer(Vector3 homePosition)
		{
			if (!CanAcceptServerInput
				|| float.IsNaN(homePosition.x) || float.IsInfinity(homePosition.x)
				|| float.IsNaN(homePosition.y) || float.IsInfinity(homePosition.y)
				|| float.IsNaN(homePosition.z) || float.IsInfinity(homePosition.z))
			{
				return;
			}

			brain.SetSpawnPosition(homePosition);
		}

		public void ResetServer()
		{
			if (!CanAcceptServerInput)
			{
				return;
			}

			MobileNPCEncounterDirector.ReleaseOptionalEvidenceSearchServer(this);
			brain.Reset();
			tactics.ClearGoal();
			playerKnowledge.Clear();
			investigatingPlayerClue = false;
			listenUntil = 0f;
			CancelAmbush();
			PublishDecisionIfChanged();
		}

		private void CancelAmbush()
		{
			ambushArmedUntil = 0f;
			ambushAttackUnlockAt = 0f;
			ambushTarget = null;
			ambushMethod = AmbushMethod.None;
			ambushMethodExpiresAt = 0f;
		}

		/// <summary>
		/// Find a sheltered point that can be reached by an unobstructed short walk.
		/// The point is chosen relative to an *aged evidence estimate*, never a
		/// hidden player's Transform. A blocked route is rejected instead of guessed.
		/// </summary>
		private void TryPlanConcealedApproach()
		{
			if (!CanAcceptServerInput || !investigatingPlayerClue)
				return;
			MobileNPCHumanoidDisposition disposition = GetComponent<MobileNPCHumanoidDisposition>();
			if (disposition == null
				|| disposition.CurrentRole != MobileNPCHumanoidDisposition.Role.Hostile
				|| !playerKnowledge.TryGetEvidence(Time.time, out Vector3 clue,
					out float confidence, out float uncertainty, out _)
				|| confidence < 0.34f || uncertainty > 12f)
				return;

			Vector3 toClue = clue - transform.position;
			toClue.y = 0f;
			if (toClue.sqrMagnitude < 16f || toClue.sqrMagnitude > 900f)
				return;
			// Acquire optional group search capacity only for a clue that is
			// geographically plausible, never for a far-away or expired hint.
			// Direct perception, urgent combat and ordinary clue investigation
			// remain outside this Director budget.
			if (!MobileNPCEncounterDirector.AllowsOptionalEvidenceSearchServer(this))
				return;

			float bestScore = float.NegativeInfinity;
			Vector3 selected = Vector3.zero;
			Vector3 direction = toClue.normalized;
			for (int i = -2; i <= 2; ++i)
			{
				Vector3 lateral = Quaternion.AngleAxis(i * 27f, Vector3.up) * direction;
				Vector3 rawPoint = transform.position + lateral * 5f;
				if (!MobileNPCSpawnService.TryFindSafeGroundPosition(rawPoint, 5f, 5f,
					RayMasks.BLOCK_COLLISION, 40f, out Vector3 ground, out _))
					continue;

				Vector3 approach = ground - transform.position;
				approach.y = 0f;
				float length = approach.magnitude;
				if (length < 2.5f || length > 7f)
					continue;

				Vector3 chestOrigin = transform.position + Vector3.up * 1f;
				RaycastHit[] pathHits = Physics.SphereCastAll(chestOrigin, 0.28f,
					approach.normalized, length, RayMasks.BLOCK_COLLISION,
					QueryTriggerInteraction.Ignore);
				bool blocked = false;
				for (int h = 0; h < pathHits.Length; ++h)
				{
					Collider obstacle = pathHits[h].collider;
					if (obstacle == null || obstacle.transform == transform
						|| obstacle.transform.IsChildOf(transform)
						|| obstacle.GetComponentInParent<Player>() != null
						|| obstacle.GetComponentInParent<MobileNPCHumanoidVitals>() != null)
						continue;
					if (pathHits[h].distance < length - 0.6f)
					{
						blocked = true;
						break;
					}
				}
				if (blocked)
					continue;

				// Concealment: environment geometry interrupts the line from
				// last-known player area to this candidate. No actor qualifies as cover.
				Vector3 sightOrigin = clue + Vector3.up * 1.35f;
				Vector3 sightTarget = ground + Vector3.up * 1.1f;
				Vector3 sightOffset = sightTarget - sightOrigin;
				if (sightOffset.sqrMagnitude < 0.2f)
					continue;
				RaycastHit[] coverHits = Physics.RaycastAll(sightOrigin,
					sightOffset.normalized, sightOffset.magnitude,
					RayMasks.BLOCK_COLLISION, QueryTriggerInteraction.Ignore);
				bool sheltered = false;
				for (int h = 0; h < coverHits.Length; ++h)
				{
					Collider obstacle = coverHits[h].collider;
					if (obstacle == null || obstacle.transform == transform
						|| obstacle.transform.IsChildOf(transform)
						|| obstacle.GetComponentInParent<Player>() != null
						|| obstacle.GetComponentInParent<MobileNPCHumanoidVitals>() != null)
						continue;
					if (coverHits[h].distance < sightOffset.magnitude - 0.7f
						&& Vector3.Angle(coverHits[h].normal, Vector3.up) > 45f)
					{
						sheltered = true;
						break;
					}
				}
				if (!sheltered)
					continue;

				Vector3 candidateOffset = clue - ground;
				candidateOffset.y = 0f;
				float score = -candidateOffset.magnitude
					+ length * 0.2f + UnityEngine.Random.Range(-0.35f, 0.35f);
				if (score > bestScore)
				{
					bestScore = score;
					selected = ground;
				}
			}

			if (bestScore > float.NegativeInfinity
				&& tactics.TryStartStalk(selected, Time.time))
			{
#if UNITY_EDITOR || DEVELOPMENT_BUILD
				Debug.Log("[MobileNPCBrainDriver] Cautious concealed approach chosen for "
					+ name + "; evidenceConfidence=" + confidence.ToString("F2") + ".", this);
#endif
				return;
			}
			// No real sheltered route was found. Do not monopolize one
			// squadmate search slot for the next eight seconds.
			MobileNPCEncounterDirector.ReleaseOptionalEvidenceSearchServer(this);
		}

		/// <summary>
		/// The normal decision brain remains authoritative. Hypotheses are useful
		/// only while investigating; each hint must also pass safe-ground validation.
		/// </summary>
		private void TryUsePlayerKnowledgeHint()
		{
			if (brain == null || brain.CurrentState != MobileNPCBrain.State.Investigating)
				return;
			// Hypotheses do NOT gain perfect player coordinates. When too many
			// squadmates are already searching the same legitimate contact,
			// stick to the base brain's original sensory search instead.
			if (!MobileNPCEncounterDirector.AllowsOptionalEvidenceSearchServer(this))
				return;

				// A hypothesis only becomes a destination after the same-ground
			// route feasibility check succeeds. The director does not own
			// navigation and no hidden target Transform is consulted.
			MobileNPCHumanoidMotor motor = GetComponent<MobileNPCHumanoidMotor>();
			if (motor == null)
				return;
			for (int attempt = 0; attempt < 2; ++attempt)
			{
				if (!playerKnowledge.TrySuggestSearchPoint(Time.time, out Vector3 hint))
				{
					MobileNPCEncounterDirector.ReleaseOptionalEvidenceSearchServer(this);
					return;
				}
				// An Alien-Isolation-style uncertain search MUST remain a
				// hypothesis. A 5m-high floor probe used to turn a nearby
				// sound into a guessed upstairs/rooftop destination. Reject
				// unsupported hints; walking between levels still requires
				// a genuine door, staircase or separately learned connector.
				if (MobileNPCSpawnService.TryFindSafeGroundPosition(hint, 1.0f, 1.5f,
					(RayMasks.BLOCK_COLLISION | RayMasks.GROUND2), 60f,
					out Vector3 ground, out Collider support, out _)
					&& support != null
					&& support.GetComponentInParent<MobileNPCHumanoidVitals>() == null
					&& support.GetComponentInParent<Zombie>() == null
					&& support.GetComponentInParent<Player>() == null
					&& Mathf.Abs(ground.y - hint.y) <= 0.55f
					&& Mathf.Abs(ground.y - transform.position.y) <= 0.65f
					&& motor.CanReachNearbyCoverServer(ground)
					&& brain.TrySetInvestigationHint(ground, Time.time))
				{
					// Commit the finite hint budget only for an accepted, physically
					// traversable goal; blocked walls/upstairs guesses cost no hint.
					playerKnowledge.ConfirmSearchPointAccepted();
					return;
				}
			}
			// All proposals were rejected by real ground/route checks; the
			// other squad members may now spend their optional evidence budget.
			MobileNPCEncounterDirector.ReleaseOptionalEvidenceSearchServer(this);
		}

		private void OnEnable()
		{
			if (hasInitialized)
			{
				MobileNPCRegistry.Register(this);
			}
		}

		private void OnDisable()
		{
			MobileNPCEncounterDirector.ReleaseOptionalEvidenceSearchServer(this);
			MobileNPCRegistry.Unregister(this);
		}

		private bool CanAcceptServerInput => Provider.isServer && hasInitialized && brain != null && tactics != null;

		private void PublishDecisionIfChanged()
		{
			if (brain == null || tactics == null)
			{
				return;
			}

			// Publish precisely the movement command the motor will execute.
			// During a defensive decision without verified ground, neither
			// consumers nor listeners may resurrect the previous attack path.
			bool hasDestination = HasDestination;
			Vector3 destination = Destination;
			MobileNPCBrain.State state = brain.CurrentState;
			MobileNPCTactics.Goal goal = tactics.CurrentGoal;

			bool changed = !hasPublishedDecision
				|| state != lastState
				|| goal != lastGoal
				|| hasDestination != lastHasDestination
				|| (hasDestination && (destination - lastDestination).sqrMagnitude > 0.04f);

			if (!changed)
			{
				return;
			}

#if UNITY_EDITOR || DEVELOPMENT_BUILD
			// Audit STATE/OWNER/GOAL transitions without logging every
			// 0.2m destination update. These are the decision points used
			// by the real motor rather than an imagined tactical plan.
			bool tacticalTransition = !hasPublishedDecision
				|| state != lastState || goal != lastGoal
				|| hasDestination != lastHasDestination;
			if (tacticalTransition && Time.time >= nextTacticalAuditAt)
			{
				nextTacticalAuditAt = Time.time + 0.8f;
				Debug.Log("[MobileNPCTacticalAudit] npc=" + name
					+ " state=" + state + " goal=" + goal
					+ " movementOwner=" + CurrentMovementOwner
					+ " hasDestination=" + hasDestination
					+ " defensivePending=" + IsDefensiveMovementPending
					+ " targetVisible="
					+ (GetComponent<MobileNPCHumanoidPerception>() != null
						&& (GetComponent<MobileNPCHumanoidPerception>().VisiblePlayer != null
							|| GetComponent<MobileNPCHumanoidPerception>().VisibleNPC != null
							|| GetComponent<MobileNPCHumanoidPerception>().VisibleZombie != null))
					+ " destination=" + (hasDestination ? destination.ToString() : "(none)"),
					this);
			}
#endif
			hasPublishedDecision = true;
			lastState = state;
			lastGoal = goal;
			lastHasDestination = hasDestination;
			lastDestination = destination;
			DecisionUpdated?.Invoke(state, goal, hasDestination, destination);
		}
	}
}
