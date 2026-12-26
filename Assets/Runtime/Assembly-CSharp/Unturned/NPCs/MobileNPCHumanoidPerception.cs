////////////////////////////////////////////////////////////////////////////////////////
// This file is part of the U3 SDK: https://github.com/smartlydressedgames/u3-sdk/    //
// Please refer to the included LICENSE.txt for copyright notice and license details. //
////////////////////////////////////////////////////////////////////////////////////////
using System.Collections.Generic;
using UnityEngine;

namespace SDG.Unturned
{
	/// <summary>
	/// Server-authoritative perception for mobile humanoids.
	/// Prioritizes visible players, then hostile mobile NPCs, then zombies using range,
	/// field-of-view, and unobstructed line-of-sight checks.
	/// </summary>
	[DisallowMultipleComponent]
	[RequireComponent(typeof(MobileNPCBrainDriver))]
	public sealed class MobileNPCHumanoidPerception : MonoBehaviour
	{
		[SerializeField, Min(1f)] private float playerSightRange = 40f;
		[SerializeField, Min(1f)] private float npcSightRange = 32f;
		[SerializeField, Range(1f, 360f)] private float fieldOfView = 120f;
		[SerializeField, Min(0.02f)] private float scanInterval = 0.2f;
		[SerializeField, Min(0.1f)] private float eyeHeight = 1.55f;
		[SerializeField, Min(0.1f)] private float targetHeight = 1.0f;
		// Layer 22 holds Unturned's navigation geometry. It is not a
		// physical opaque facade and must not act as an eyesight wall.
		// Keep actual level/building/player colliders in the LOS mask.
		//
		// 2026-12-13: the old mask (~NAVMESH) also contained SMALL, DEBRIS,
		// ITEM, LOGIC, CLIP (invisible walls), WATER, TRAP, IGNORE_RAYCAST...
		// so curtains, plants, window frames/props and invisible volumes
		// blinded NPCs at windows, while the player sees through them.
		// Now: the same solid layers that block a native sentry gun
		// (RayMasks.BLOCK_SENTRY) plus the bodies that can be SEEN
		// (players, zombies, NPC agents, animals), because the sight test
		// needs the ray to hit the target itself.
		[SerializeField] private LayerMask obstructionMask = RayMasks.BLOCK_SENTRY
			| RayMasks.PLAYER | RayMasks.ENEMY | RayMasks.AGENT | RayMasks.ENTITY;
		private float nextBlockedSightLogAt;

		private MobileNPCBrainDriver brain;
		private MobileNPCHumanoidMotor motor;
		private MobileNPCHumanoidDisposition disposition;
		private MobileNPCHumanoidRangedCombat rangedCombat;
		private float scopedReadyAt;
		private float nextScanTime;
		private Player visiblePlayer;
		private MobileNPCHumanoidDisposition visibleNPC;
		private Zombie visibleZombie;
		private readonly RaycastHit[] sightHits = new RaycastHit[16];
		// Same principle as PlayerLook.getEyesPosition(): cast from the
		// animated head, not from the CharacterController's feet/root.
		private Transform eyeSkull;
		public Vector3 GetEyePositionWorld()
		{
			if (eyeSkull == null)
				eyeSkull = transform.Find("HumanoidVisual/Root/Skeleton/Spine/Skull");
			if (eyeSkull == null)
				return transform.position + Vector3.up * eyeHeight;
			// Small forward offset prevents the sight ray from beginning
			// inside the NPC's own skull hit collider.
			Vector3 point = eyeSkull.position
				+ transform.forward * 0.16f + Vector3.up * 0.07f;
			// Misconfigured visual hierarchies must not yield ground-level
			// eyesight or an out-of-body sensor.
			float relativeHeight = point.y - transform.position.y;
			if (relativeHeight < 0.95f || relativeHeight > 2.25f)
				return transform.position + Vector3.up * eyeHeight;
			return point;
		}

		// Shared scratch storage avoids FindObjectsOfType allocations for every NPC scan.
		// Unity gameplay updates run on the main thread, so this list is not concurrently accessed.
		private static readonly List<MobileNPCBrainDriver> candidateDrivers = new List<MobileNPCBrainDriver>(32);

		public Player VisiblePlayer => Provider.isServer ? visiblePlayer : null;
		public MobileNPCHumanoidDisposition VisibleNPC => Provider.isServer ? visibleNPC : null;
		public Zombie VisibleZombie => Provider.isServer ? visibleZombie : null;

		private void Awake()
		{
			brain = GetComponent<MobileNPCBrainDriver>();
			motor = GetComponent<MobileNPCHumanoidMotor>();
			disposition = GetComponent<MobileNPCHumanoidDisposition>();
			rangedCombat = GetComponent<MobileNPCHumanoidRangedCombat>();
			// Existing Unity prefabs may still serialize the previous 20m
			// default, overriding the field initializer in this component.
			playerSightRange = Mathf.Max(40f, playerSightRange);
			scopedReadyAt = Time.time + Random.Range(1f, 2f);
		}

		private void Update()
		{
			if (!Provider.isServer || brain == null || Time.time < nextScanTime)
			{
				return;
			}

			nextScanTime = Time.time + Mathf.Max(0.02f, scanInterval);
			// LOD (2026-12-26): longe de todos os jogadores, olhar ao redor 1x por
			// segundo basta (os raycasts de visao sao o custo principal aqui).
			if (motor != null && motor.IsFarFromPlayersLod)
				nextScanTime = Time.time + Mathf.Max(1f, scanInterval);
			// Scope observation requires real physical steadiness.
			if ((motor != null && motor.IsMoving) || rangedCombat == null
				|| rangedCombat.OpticZoom < 2.5f)
				scopedReadyAt = Time.time + 0.9f;
			if (disposition == null)
			{
				visiblePlayer = null;
				visibleNPC = null;
				visibleZombie = null;
				brain.ResetServer();
				if (motor != null)
				{
					motor.SetTargetVisibleFromServer(false);
				}
				return;
			}

			ClearDeadSelectedTarget();
			// All roles may LOOK at players; only an intrinsically hostile NPC
			// or a recently attacked survivor may SELECT one for combat.
			Player playerCandidate = FindVisiblePlayer();
			MobileNPCHumanoidDisposition npcCandidate = disposition.CanEngageMobileNPCs ? FindVisibleNPC() : null;
			Zombie zombieCandidate = FindVisibleZombie();

			// A critically wounded survivor should break contact with nearby zombies instead
			// of continuing to trade melee hits until death. Only initiate this once per
			// retreat so repeated perception scans do not keep resetting its escape route.
			MobileNPCHumanoidVitals ownVitals = GetComponent<MobileNPCHumanoidVitals>();
			if (playerCandidate == null && npcCandidate == null && zombieCandidate != null
				&& ownVitals != null && ownVitals.HealthFraction <= 0.22f
				&& brain.CurrentGoal != MobileNPCTactics.Goal.Retreat)
			{
				brain.ReportIncomingFire(zombieCandidate.transform.position, zombieCandidate.transform);
			}

			// Players have priority over hostile mobile NPCs. A previously selected
			// player also retains target priority during the brain's short occlusion
			// memory; do not replace that target with a nearer NPC while the player is
			// behind cover. Visibility remains false during occlusion, so aiming/fire
			// integrations must still require fresh line-of-sight evidence.
			// A visible selected enemy is the current objective, regardless of
			// another candidate's category or proximity. Finish this engagement
			// unless visibility is lost, the enemy dies, or a separate explicit
			// defensive override changes the brain's selected target.
			if (npcCandidate != null && npcCandidate.transform == brain.Target)
			{
				visiblePlayer = null;
				visibleNPC = npcCandidate;
				visibleZombie = null;
				brain.ReportVisibleTarget(npcCandidate.transform);
			}
			else if (zombieCandidate != null && zombieCandidate.transform == brain.Target)
			{
				visiblePlayer = null;
				visibleNPC = null;
				visibleZombie = zombieCandidate;
				brain.ReportVisibleTarget(zombieCandidate.transform);
			}
			else if (playerCandidate != null && disposition.CanEngagePlayer(playerCandidate))
			{
				visiblePlayer = playerCandidate;
				visibleNPC = null;
				visibleZombie = null;
				brain.ReportVisibleTarget(playerCandidate.transform);
			}
			else if (HasRememberedPlayerTarget())
			{
				visiblePlayer = null;
				visibleNPC = null;
				visibleZombie = null;
			}
			else if (npcCandidate != null)
			{
				visiblePlayer = null;
				visibleNPC = npcCandidate;
				visibleZombie = null;
				brain.ReportVisibleTarget(npcCandidate.transform);
				MobileNPCGroupMember groupContact = GetComponent<MobileNPCGroupMember>();
				if (groupContact != null)
					groupContact.BroadcastLocalThreatServer(npcCandidate.transform.position);
			}
			else if (zombieCandidate != null)
			{
				visiblePlayer = null;
				visibleNPC = null;
				visibleZombie = zombieCandidate;
				brain.ReportVisibleTarget(zombieCandidate.transform);
				MobileNPCGroupMember zombieGroupContact = GetComponent<MobileNPCGroupMember>();
				if (zombieGroupContact != null)
					zombieGroupContact.BroadcastLocalThreatServer(zombieCandidate.transform.position);
			}
			else if (playerCandidate != null)
			{
				// A nonthreatening player may be seen and recognized without
				// being targeted, stalked, chased or triggering stealth.
				// Actual verified aggression changes CanEngagePlayer separately.
				visiblePlayer = playerCandidate;
				visibleNPC = null;
				visibleZombie = null;
				brain.ReportNonThreateningPlayerSightServer();
			}
			else
			{
				visiblePlayer = null;
				visibleNPC = null;
				visibleZombie = null;
			}

			if (motor != null)
			{
				// Visibility used for combat gait must refer to a legally
				// engageable target, not a friendly player simply nearby.
				motor.SetTargetVisibleFromServer(
					visiblePlayer != null && disposition.CanEngagePlayer(visiblePlayer)
					|| visibleNPC != null || visibleZombie != null);
			}
		}

		private void ClearDeadSelectedTarget()
		{
			if (brain == null || brain.CurrentState != MobileNPCBrain.State.Pursuing || brain.Target == null)
				return;

			Transform selected = brain.Target;
			Player selectedPlayer = selected.GetComponent<Player>();
			if (selectedPlayer == null)
				selectedPlayer = selected.GetComponentInParent<Player>();
			if (selectedPlayer != null)
			{
				if (selectedPlayer.life == null || selectedPlayer.life.isDead
					|| disposition == null || !disposition.CanEngagePlayer(selectedPlayer))
					brain.ResetServer();
				return;
			}

			MobileNPCHumanoidDisposition selectedNPC = selected.GetComponent<MobileNPCHumanoidDisposition>();
			if (selectedNPC == null)
				selectedNPC = selected.GetComponentInParent<MobileNPCHumanoidDisposition>();
			if (selectedNPC != null)
			{
				MobileNPCHumanoidVitals vitals = selectedNPC.GetComponent<MobileNPCHumanoidVitals>();
				if (vitals == null || vitals.IsDead || !selectedNPC.gameObject.activeInHierarchy)
					brain.ResetServer();
				return;
			}

			Zombie selectedZombie = selected.GetComponent<Zombie>();
			if (selectedZombie == null)
				selectedZombie = selected.GetComponentInParent<Zombie>();
			if (selectedZombie != null && (selectedZombie.isDead || !selectedZombie.gameObject.activeInHierarchy))
				brain.ResetServer();
		}

		private bool HasRememberedPlayerTarget()
		{
			if (brain == null || brain.CurrentState != MobileNPCBrain.State.Pursuing || brain.Target == null)
			{
				return false;
			}

			Player selectedPlayer = brain.Target.GetComponent<Player>();
			if (selectedPlayer == null)
			{
				selectedPlayer = brain.Target.GetComponentInParent<Player>();
			}
			return selectedPlayer != null && selectedPlayer.life != null && !selectedPlayer.life.isDead
				&& selectedPlayer.gameObject.activeInHierarchy;
		}

		private float GetObservationRange(float normal)
		{
			return rangedCombat != null && Time.time >= scopedReadyAt
				? Mathf.Max(normal, rangedCombat.GetScopedObservationRange(normal))
				: normal;
		}

		/// <summary>A real optic widens distance, not angle of awareness.
		/// Remote contacts require a narrow forward optical cone and the
		/// ordinary server LOS checks, never a free view across the map.</summary>
		private bool IsInsideObservationCone(Vector3 direction, float distanceSquared, float normalRange)
		{
			float cone = fieldOfView * 0.5f;
			if (distanceSquared > normalRange * normalRange)
			{
				float zoom = rangedCombat != null ? rangedCombat.OpticZoom : 1f;
				if (zoom < 2.5f || Time.time < scopedReadyAt)
					return false;
				cone = Mathf.Min(cone, Mathf.Clamp(34f / Mathf.Sqrt(zoom), 9f, 18f));
			}
			// The body faces horizontally while the eyes can look up/down.
			// A single 3D cone wrongly rejects rooftop targets at steep
			// elevation despite a clear view. Keep horizontal and vertical
			// limits independent; existing LOS rays still block solid walls.
			Vector3 flatForward = transform.forward;
			flatForward.y = 0f;
			Vector3 flatDirection = direction;
			flatDirection.y = 0f;
			if (flatForward.sqrMagnitude > 0.0001f
				&& flatDirection.sqrMagnitude > 0.0001f
				&& Vector3.Angle(flatForward, flatDirection) > cone)
				return false;
			float horizontalDistance = Mathf.Sqrt(flatDirection.sqrMagnitude);
			float elevation = Mathf.Atan2(direction.y, horizontalDistance) * Mathf.Rad2Deg;
			return elevation <= 75f && elevation >= -65f;
		}

		private MobileNPCHumanoidDisposition FindVisibleNPC()
		{
			MobileNPCRegistry.CopyActiveDrivers(candidateDrivers);
			MobileNPCHumanoidDisposition best = null;
			float bestDistanceSquared = GetObservationRange(npcSightRange);
			bestDistanceSquared *= bestDistanceSquared;
			float maximumSightDistanceSquared = bestDistanceSquared;
			int distantOpticalChecks = 0;
			Vector3 eye = GetEyePositionWorld();

			for (int i = 0; i < candidateDrivers.Count; ++i)
			{
				MobileNPCBrainDriver candidateDriver = candidateDrivers[i];
				MobileNPCHumanoidDisposition candidate = candidateDriver != null ? candidateDriver.GetComponent<MobileNPCHumanoidDisposition>() : null;
				if (candidate == null || candidate == disposition || !candidate.isActiveAndEnabled
					|| !candidate.gameObject.activeInHierarchy || !disposition.IsHostileTo(candidate))
				{
					continue;
				}

				MobileNPCHumanoidVitals vitals = candidate.GetComponent<MobileNPCHumanoidVitals>();
				if (vitals == null || vitals.IsDead)
				{
					continue;
				}

				Vector3 target = candidate.transform.position + Vector3.up * targetHeight;
				Vector3 offset = target - eye;
				float distanceSquared = offset.sqrMagnitude;
				if (distanceSquared < 0.01f || distanceSquared > maximumSightDistanceSquared
					|| (distanceSquared > bestDistanceSquared && candidate.transform != brain.Target))
				{
					continue;
				}

				Vector3 direction = offset.normalized;
				if (!IsInsideObservationCone(direction, distanceSquared,
					npcSightRange))
				{
					continue;
				}

				// Prevent scope scanning from raycasting every remote actor.
				if (distanceSquared > npcSightRange * npcSightRange
					&& ++distantOpticalChecks > 3) continue;
				Transform nearestTransform = FindNearestSightTransform(eye, direction, Mathf.Sqrt(distanceSquared));

				// Fail closed when the ray did not confirm a collider before the target.
				// Treating an empty result as visible can make agents shoot through walls
				// when the prefab's obstruction mask is misconfigured.
				if (nearestTransform == null)
				{
					// Player capsules are not guaranteed to be on the
					// raycastable mask in every SDK/gameplay configuration.
					// As with zombie sight, a completely clear ray gives
					// positive optical evidence without revealing a player
					// behind ANY real solid wall or closed door.
					if (Physics.Linecast(eye, target, obstructionMask,
						QueryTriggerInteraction.Ignore))
						continue;
					if (candidate.transform == brain.Target)
						return candidate;
					best = candidate;
					bestDistanceSquared = distanceSquared;
					continue;
				}

				if (nearestTransform != null)
				{
					MobileNPCHumanoidDisposition hitNPC = nearestTransform.GetComponent<MobileNPCHumanoidDisposition>();
					if (hitNPC == null)
					{
						hitNPC = nearestTransform.GetComponentInParent<MobileNPCHumanoidDisposition>();
					}
					if (hitNPC != candidate)
					{
						continue;
					}
				}

				// Prefer an already-selected, still-visible enemy over a nearer newcomer.
				if (candidate.transform == brain.Target)
					return candidate;
				best = candidate;
				bestDistanceSquared = distanceSquared;
			}

			return best;
		}

		private Zombie FindVisibleZombie()
		{
			List<Zombie> zombies = ZombieManager.AllZombies;
			if (zombies == null)
				return null;

			Zombie best = null;
			float bestDistanceSquared = GetObservationRange(npcSightRange);
			bestDistanceSquared *= bestDistanceSquared;
			float maximumSightDistanceSquared = bestDistanceSquared;
			int distantOpticalChecks = 0;
			Vector3 eye = GetEyePositionWorld();
			for (int i = 0; i < zombies.Count; ++i)
			{
				Zombie candidate = zombies[i];
				if (candidate == null || candidate.isDead || !candidate.gameObject.activeInHierarchy)
					continue;

				Vector3 target = candidate.transform.position + Vector3.up * targetHeight;
				Vector3 offset = target - eye;
				float distanceSquared = offset.sqrMagnitude;
				if (distanceSquared < 0.01f || distanceSquared > maximumSightDistanceSquared
					|| (distanceSquared > bestDistanceSquared && candidate.transform != brain.Target))
					continue;

				Vector3 direction = offset.normalized;
				// Close threats are allowed to trigger a defensive response from any side.
				// This prevents a zombie reaching the NPC's back from being ignored solely
				// because the NPC happened to be roaming in the opposite direction.
				if (!IsInsideObservationCone(direction, distanceSquared, npcSightRange)
					&& distanceSquared > 64f)
					continue;

				// Three remote optical LOS probes per scan, even near big hordes.
				if (distanceSquared > npcSightRange * npcSightRange
					&& ++distantOpticalChecks > 3) continue;
				float distance = Mathf.Sqrt(distanceSquared);
				Transform nearestTransform = FindNearestSightTransform(eye, direction, distance);
				if (nearestTransform == null)
				{
					// Some zombie prefabs expose their damage collider differently from the
					// sight ray. Accept only a truly unobstructed ray as a fallback; a wall
					// hit still blocks acquisition.
					if (Physics.Linecast(eye, target, obstructionMask, QueryTriggerInteraction.Ignore))
						continue;
				}
				else
				{
					Zombie hitZombie = nearestTransform.GetComponent<Zombie>();
					if (hitZombie == null)
						hitZombie = nearestTransform.GetComponentInParent<Zombie>();
					if (hitZombie != candidate)
						continue;
				}

				// Prefer an already-selected, still-visible enemy over a nearer newcomer.
				if (candidate.transform == brain.Target)
					return candidate;
				best = candidate;
				bestDistanceSquared = distanceSquared;
			}
			return best;
		}

		private Player FindVisiblePlayer()
		{
			Player best = null;
			float bestDistanceSquared = GetObservationRange(playerSightRange);
			bestDistanceSquared *= bestDistanceSquared;
			float maximumSightDistanceSquared = bestDistanceSquared;
			Vector3 eye = GetEyePositionWorld();

			// Iterate the authoritative connected-player collection instead of allocating
			// a fresh scene-wide Player array for every NPC scan.
			if (Provider.clients == null)
			{
				return null;
			}

			for (int i = 0; i < Provider.clients.Count; ++i)
			{
				SteamPlayer steamPlayer = Provider.clients[i];
				Player candidate = steamPlayer != null ? steamPlayer.player : null;
				if (candidate == null || candidate == GetComponent<Player>()
					|| candidate.life == null || candidate.life.isDead
					|| candidate.gameObject == null || !candidate.gameObject.activeInHierarchy)
				{
					continue;
				}

				Vector3 target = candidate.transform.position + Vector3.up * targetHeight;
				Vector3 offset = target - eye;
				float distanceSquared = offset.sqrMagnitude;
				if (distanceSquared < 0.01f || distanceSquared > maximumSightDistanceSquared
					|| (distanceSquared > bestDistanceSquared && candidate.transform != brain.Target))
				{
					continue;
				}

				Vector3 direction = offset.normalized;
				if (!IsInsideObservationCone(direction, distanceSquared,
					playerSightRange))
				{
					continue;
				}

				Transform nearestTransform = FindNearestSightTransform(eye, direction, Mathf.Sqrt(distanceSquared));

				// Require positive line-of-sight evidence instead of accepting a target
				// when the ray query returns no colliders.
				if (nearestTransform == null)
				{
					continue;
				}

				if (nearestTransform != null)
				{
					Player hitPlayer = nearestTransform.GetComponent<Player>();
					if (hitPlayer == null)
					{
						hitPlayer = nearestTransform.GetComponentInParent<Player>();
					}

					if (hitPlayer != candidate)
					{
						// A doorway edge or a low sill may occlude the
						// torso while the player's upper body is exposed.
						// Require a second independent, unobstructed head
						// ray; never treat an opaque wall as transparent.
						Vector3 headPoint = candidate.transform.position + Vector3.up * 1.65f;
						Vector3 headOffset = headPoint - eye;
						if (headOffset.sqrMagnitude <= 0.01f)
							continue;
						Transform headHit = FindNearestSightTransform(eye,
							headOffset.normalized, headOffset.magnitude);
						Player headPlayer = headHit != null
							? headHit.GetComponentInParent<Player>() : null;
						if (headPlayer != candidate
							&& (headHit != null || Physics.Linecast(eye,
								headPoint, obstructionMask, QueryTriggerInteraction.Ignore)))
						{
							// Diagnostic for windows: name the collider that hid
							// the player, so we know if it is glass, a frame or a wall.
							if (Time.time >= nextBlockedSightLogAt)
							{
								nextBlockedSightLogAt = Time.time + 3f;
								Transform blocker = headHit != null ? headHit : nearestTransform;
								Debug.Log("[MobileNPCSight] Player hidden from " + name
									+ " by collider=" + (blocker != null ? blocker.name : "?")
									+ " root=" + (blocker != null ? blocker.root.name : "?")
									+ " layer=" + (blocker != null ? LayerMask.LayerToName(blocker.gameObject.layer) : "?")
									+ " distance=" + Mathf.Sqrt(distanceSquared).ToString("0.0") + "m.", this);
							}
							continue;
						}
					}
				}

				// Prefer an already-selected, still-visible enemy over a nearer newcomer.
				if (candidate.transform == brain.Target)
					return candidate;
				best = candidate;
				bestDistanceSquared = distanceSquared;
			}

			return best;
		}
		/// <summary>
		/// Returns the nearest collider along the sight ray, excluding this NPC's own rig.
		/// The allocating fallback is used only when the reusable hit buffer saturates,
		/// because a full NonAlloc buffer does not guarantee it contains the nearest hit.
		/// </summary>
		private Transform FindNearestSightTransform(Vector3 origin, Vector3 direction, float distance)
		{
			int hitCount = Physics.RaycastNonAlloc(origin, direction, sightHits, distance,
				obstructionMask, QueryTriggerInteraction.Ignore);
			float nearestDistance = float.PositiveInfinity;
			Transform nearestTransform = null;

			if (hitCount == sightHits.Length)
			{
				RaycastHit[] overflowHits = Physics.RaycastAll(origin, direction, distance,
					obstructionMask, QueryTriggerInteraction.Ignore);
				for (int i = 0; i < overflowHits.Length; ++i)
				{
					Transform hitTransform = overflowHits[i].transform;
					if (hitTransform == null || hitTransform == transform || hitTransform.IsChildOf(transform))
					{
						continue;
					}
					if (overflowHits[i].distance < nearestDistance)
					{
						nearestDistance = overflowHits[i].distance;
						nearestTransform = hitTransform;
					}
				}
				return nearestTransform;
			}

			for (int i = 0; i < hitCount; ++i)
			{
				Transform hitTransform = sightHits[i].transform;
				if (hitTransform == null || hitTransform == transform || hitTransform.IsChildOf(transform))
				{
					continue;
				}
				if (sightHits[i].distance < nearestDistance)
				{
					nearestDistance = sightHits[i].distance;
					nearestTransform = hitTransform;
				}
			}
			return nearestTransform;
		}

	}
}