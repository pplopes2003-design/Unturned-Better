////////////////////////////////////////////////////////////////////////////////////////
// This file is part of the U3 SDK: https://github.com/smartlydressedgames/u3-sdk/    //
// Please refer to the included LICENSE.txt for copyright notice and license details. //
////////////////////////////////////////////////////////////////////////////////////////
using UnityEngine;
using SDG.Unturned;

namespace Unturned2.Line2
{
    /// <summary>
    /// Associates one physical Entity-layer hit collider with an anatomical region.
    /// This is a marker, not a second health owner: all damage goes through the
    /// parent PrototypeNpcVitals exactly once after server ray validation.
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Collider))]
    public sealed class Line2MobileNPCBodyHitbox : MonoBehaviour
    {
        [SerializeField] private Line2MobileNPCInjurySystem.BodyPart bodyPart
            = Line2MobileNPCInjurySystem.BodyPart.Torso;

        // Exact Player_Server / Player_Client anatomy:
        // Skull, Spine, Left_Arm, Right_Arm, Left_Leg, Right_Leg.
        // Six BoxColliders, six existing damage regions, one health owner.
        public const int ExpectedAnatomicalVolumes = 6;
        public Line2MobileNPCInjurySystem.BodyPart BodyPart => bodyPart;

        private void OnEnable()
        {
            // Physics.IgnoreCollision is not persistent across deactivation.
            // The prefab is assembled while INACTIVE, so its earlier bootstrap
            // ignore requests may be discarded by Unity. Reapply on each
            // actually enabled NPC instance; never let anatomical damage
            // colliders push the movement CharacterController around.
            Collider ownCollider = GetComponent<Collider>();
            CharacterController mover = GetComponentInParent<CharacterController>();
            if (ownCollider != null && mover != null && ownCollider.enabled && mover.enabled)
                Physics.IgnoreCollision(ownCollider, mover, true);
        }

        private static bool _selfTestLogged;

        private void Start()
        {
            // One diagnostic per game session, on the first torso hitbox:
            // can the SAME ray mask the native gun uses (DAMAGE_CLIENT)
            // actually see this trigger? If not, no shot can ever report
            // an NPC hit, and the problem is layer/physics, not damage.
            if (_selfTestLogged || bodyPart != Line2MobileNPCInjurySystem.BodyPart.Torso)
                return;
            _selfTestLogged = true;
            try
            {
                Collider own = GetComponent<Collider>();
                if (own == null || !own.enabled) return;
                Physics.SyncTransforms();
                Vector3 center = own.bounds.center;
                Vector3 from = center + transform.root.forward * 3f + Vector3.up * 0.05f;
                Vector3 dir = (center - from).normalized;
                RaycastHit hit;
                bool any = Physics.Raycast(from, dir, out hit, 4f, RayMasks.DAMAGE_CLIENT);
                // An arm in front of the torso is still this NPC's hitbox.
                if (any && hit.collider.GetComponent<Line2MobileNPCBodyHitbox>() != null &&
                    hit.collider.transform.root == transform.root)
                    ProbeLogger.Log("NPC_HITBOX_RAYCAST_OK: gun mask sees NPC hitbox '" +
                        hit.collider.name + "' (layer=" + hit.collider.gameObject.layer +
                        " tag=" + hit.collider.tag + ")");
                else
                    ProbeLogger.Log("NPC_HITBOX_RAYCAST_FAIL: gun mask hit " +
                        (any ? "'" + hit.collider.name + "' layer=" + hit.collider.gameObject.layer
                             : "nothing") +
                        " instead of torso (layer=" + gameObject.layer + " trigger=" + own.isTrigger +
                        " rigidbody=" + (own.attachedRigidbody != null
                            ? own.attachedRigidbody.name + " detectCollisions=" + own.attachedRigidbody.detectCollisions
                            : "none") +
                        " queriesHitTriggers=" + Physics.queriesHitTriggers + ")");
            }
            catch (System.Exception ex)
            {
                ProbeLogger.Log("NPC_HITBOX_RAYCAST_ERROR: " + ex.GetType().Name + " " + ex.Message);
            }
        }

        /// <summary>
        /// Called when constructing the inactive runtime template. Avoids relying
        /// on prefab-edited components or inaccurate inferred limb from ELimb.
        /// </summary>
        public void Configure(Line2MobileNPCInjurySystem.BodyPart part)
        {
            bodyPart = part;
        }

        public static bool TryResolve(Transform hitTransform, out Line2MobileNPCInjurySystem.BodyPart part)
        {
            part = Line2MobileNPCInjurySystem.BodyPart.Torso;
            if (hitTransform == null)
                return false;

            // GetComponentInParent lets the ray hit a collider child of a
            // labeled body region without depending on layer/tag assumptions.
            Line2MobileNPCBodyHitbox marker = hitTransform.GetComponentInParent<Line2MobileNPCBodyHitbox>();
            if (marker == null)
                return false;
            PrototypeNpcVitals vitals = marker.GetComponentInParent<PrototypeNpcVitals>();
            if (vitals == null || vitals.IsDead)
                return false;
            part = marker.bodyPart;
            return true;
        }
    }
}
