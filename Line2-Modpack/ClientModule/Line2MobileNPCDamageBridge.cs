////////////////////////////////////////////////////////////////////////////////////////
// This file is part of the U3 SDK: https://github.com/smartlydressedgames/u3-sdk/    //
// Please refer to the included LICENSE.txt for copyright notice and license details. //
////////////////////////////////////////////////////////////////////////////////////////
using UnityEngine;
using SDG.Unturned;

namespace Unturned2.Line2
{
	/// <summary>
	/// Small server-side adapter for validated hits against mobile humanoid NPC colliders.
	/// Native hit detection must call this after it has resolved and validated the hit.
	/// This class does not change the vanilla client hit-report/network protocol by itself.
	/// </summary>
	public static class Line2MobileNPCDamageBridge
	{
		/// <summary>
		/// Applies one validated hit to the NPC owning the hit collider.
		/// Returns false when the collider is not part of a live mobile NPC or the hit is invalid.
		/// </summary>
        /// <summary>
        /// Recover a custom NPC hit volume on the authoritative listen-server.
        /// Vanilla InputInfo serialization may omit its colliderTransform when
        /// the ray type is NONE (MobileNPC is neither Player nor Zombie).
        /// NEVER trust only the client hitmarker: require the server's own
        /// first unobstructed physics ray to hit an active NPC anatomical
        /// collider close to the reported point. World geometry uses the
        /// native DAMAGE_SERVER geometry plus CLIP/VEHICLE blockers and
        /// the NPC ENTITY layer.
        /// </summary>
        public static bool TryResolvePhysicalServerHit(Vector3 origin,
            Vector3 reportedPoint, float maximumRange, out Transform hitTransform)
        {
            float unused;
            return TryResolvePhysicalServerHit(origin, reportedPoint,
                maximumRange, out hitTransform, out unused);
        }

        public static bool TryResolvePhysicalServerHit(Vector3 origin,
            Vector3 reportedPoint, float maximumRange, out Transform hitTransform,
            out float physicalHitDistance)
        {
            string unusedReason;
            return TryResolvePhysicalServerHit(origin, reportedPoint,
                maximumRange, null, out hitTransform, out physicalHitDistance,
                out unusedReason);
        }

        /// <summary>
        /// Same authoritative first-contact trace, plus:
        /// - shooterRoot: colliders that belong to the SHOOTER are skipped.
        ///   The ray starts at the shooter's eye (look.aim), so on a
        ///   listen host it can touch the shooter's own arm/body hitboxes
        ///   first. Vanilla DamageTool.raycast has the same problem and
        ///   handles it with ignorePlayer. Skipping your own body never
        ///   lets a bullet pass through a wall, vehicle or another actor.
        /// - rejectReason: names the first collider that blocked the hit,
        ///   so probe.log shows WHY a hit was rejected.
        /// </summary>
        public static bool TryResolvePhysicalServerHit(Vector3 origin,
            Vector3 reportedPoint, float maximumRange, Transform shooterRoot,
            out Transform hitTransform, out float physicalHitDistance,
            out string rejectReason)
        {
            hitTransform = null;
            physicalHitDistance = 0f;
            rejectReason = null;
            if (!Provider.isServer || !Level.isLoaded || maximumRange <= 0f)
            {
                rejectReason = "not server / level not loaded";
                return false;
            }
            Vector3 difference = reportedPoint - origin;
            float length = difference.magnitude;
            if (length < 0.05f || length > maximumRange + 1.0f
                || float.IsNaN(length) || float.IsInfinity(length))
            {
                rejectReason = "invalid distance " + length.ToString("F1");
                return false;
            }

            // Players/zombies and physical clip/vehicle volumes must
            // block fallback player bullets too, not just map geometry.
            int mask = RayMasks.DAMAGE_SERVER | RayMasks.BLOCK_COLLISION
                | RayMasks.ENTITY | RayMasks.PLAYER | RayMasks.ENEMY;
            // The native NPC locomotion CharacterController (AGENT layer)
            // can be closer than its anatomical trigger volumes. A single
            // Physics.Raycast then rejects every firearm hit even though the
            // six original bone colliders are correctly installed.
            // Sort all contacts and skip ONLY this same NPC's root motor
            // and the shooter's own body; never skip map obstacles, other
            // NPCs, other players or vehicles.
            RaycastHit[] contacts = Physics.RaycastAll(
                origin, difference / length,
                Mathf.Min(length + 0.75f, maximumRange + 1f),
                mask, QueryTriggerInteraction.Collide);
            if (contacts == null || contacts.Length == 0)
            {
                rejectReason = "server ray touched nothing";
                return false;
            }
            System.Array.Sort(contacts, (left, right) =>
                left.distance.CompareTo(right.distance));
            PrototypeNpcVitals firstNpc = null;
            for (int i = 0; i < contacts.Length; ++i)
            {
                RaycastHit contact = contacts[i];
                Collider candidate = contact.collider;
                if (candidate == null)
                    continue;
                if (contact.distance > length + 0.75f)
                {
                    rejectReason = "no NPC hitbox before reported point";
                    return false;
                }
                // The shooter's own colliders are not an obstruction.
                if (shooterRoot != null &&
                    candidate.transform.IsChildOf(shooterRoot))
                    continue;
                PrototypeNpcVitals owner =
                    candidate.GetComponentInParent<PrototypeNpcVitals>();
                if (owner == null || owner.IsDead)
                {
                    // a real obstruction, never shoot through it
                    rejectReason = "blocked by " + Describe(candidate, contact.distance) +
                        (HitboxLater(contacts, i + 1, length) ? " [npc-on-ray]" : "");
                    return false;
                }
                if (firstNpc != null && firstNpc != owner)
                {
                    rejectReason = "another NPC in front: " + Describe(candidate, contact.distance) +
                        " [npc-on-ray]";
                    return false; // another actor cannot be transparent
                }
                if (firstNpc == null)
                    firstNpc = owner;
                if (candidate.GetComponent<Line2MobileNPCBodyHitbox>() != null)
                {
                    physicalHitDistance = contact.distance;
                    hitTransform = candidate.transform;
                    return true;
                }
                // Only the actor's own movement collider is transparent
                // to the bone-volume search. Other arbitrary unmarked
                // colliders are physical obstructions.
                if (!(candidate is CharacterController) ||
                    candidate.gameObject != owner.gameObject)
                {
                    rejectReason = "unmarked NPC collider: " + Describe(candidate, contact.distance) +
                        " [npc-on-ray]";
                    return false;
                }
            }
            rejectReason = "ray ended without NPC hitbox";
            return false;
        }

        // Diagnostic only: was a live NPC hitbox further along the same
        // ray? Separates "ordinary shot into the ground" from "NPC hit
        // rejected because something sat in front of it".
        private static bool HitboxLater(RaycastHit[] sorted, int start, float length)
        {
            for (int k = start; k < sorted.Length; ++k)
            {
                Collider c = sorted[k].collider;
                if (c == null || sorted[k].distance > length + 0.75f) continue;
                if (c.GetComponent<Line2MobileNPCBodyHitbox>() != null)
                    return true;
            }
            return false;
        }

        private static string Describe(Collider collider, float distance)
        {
            if (collider == null) return "null";
            return "'" + collider.name + "' layer=" + collider.gameObject.layer +
                " tag=" + collider.tag + " trigger=" + collider.isTrigger +
                " at " + distance.ToString("F2") + "m";
        }

		public static bool TryApplyValidatedHit(Collider hitCollider, float damage,
			Vector3 hitImpulse, Transform attacker)
		{
			if (!Provider.isServer || hitCollider == null)
				return false;

			PrototypeNpcVitals vitals = hitCollider.GetComponent<PrototypeNpcVitals>();
			if (vitals == null)
				vitals = hitCollider.GetComponentInParent<PrototypeNpcVitals>();

			if (vitals == null || vitals.IsDead)
				return false;

			return vitals.ApplyDamage(damage, hitImpulse, attacker);
		}

		/// <summary>
		/// Applies one validated hit with explicit body-region injury metadata.
		/// The caller must classify the body region from verified hit data, not guess it.
		/// </summary>
		public static bool TryApplyValidatedHitToPart(Collider hitCollider, float damage,
			Line2MobileNPCInjurySystem.BodyPart bodyPart, bool causeBleeding, bool causeFracture,
			Line2MobileNPCInjurySystem.BleedingSeverity severity, Vector3 hitImpulse, Transform attacker)
		{
			if (!Provider.isServer || hitCollider == null)
				return false;

			PrototypeNpcVitals vitals = hitCollider.GetComponent<PrototypeNpcVitals>();
			if (vitals == null)
				vitals = hitCollider.GetComponentInParent<PrototypeNpcVitals>();

			if (vitals == null || vitals.IsDead)
				return false;

			// Injury metadata and health loss are committed once, with the attacker preserved.
			return vitals.ApplyDamageToPart(damage, bodyPart, causeBleeding, causeFracture,
				severity, hitImpulse, attacker);
		}
	}
}
