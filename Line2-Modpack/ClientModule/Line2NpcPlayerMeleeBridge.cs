using System;
using System.Reflection;
using SDG.Unturned;
using UnityEngine;

namespace Unturned2.Line2
{
    /// <summary>
    /// Player melee weapons and fists against Line 2 mobile NPCs, for LOCAL
    /// singleplayer / listen host only (same scope as the gun bridge).
    ///
    /// Vanilla classifies a hit on an NPC hitbox (tag Environment) as
    /// ERaycastInfoType.NONE and deals no damage. Unturned exposes no melee
    /// hit event, so this bridge:
    ///   1. detects the exact native strike moment (fists: the public
    ///      PlayerEquipment.OnPunch_Global; melee: the moment UseableMelee
    ///      leaves its "using" state, which is when vanilla fire() runs);
    ///   2. sweeps a short strike volume (sphere) along the player's aim,
    ///      limited to the weapon's own range;
    ///   3. requires the server's first-contact validator to confirm that
    ///      no wall, vehicle or other actor stands between attacker and
    ///      the NPC hitbox;
    ///   4. applies vanilla damage math once through PrototypeNpcVitals.
    /// It never edits vanilla PLAYER/ZOMBIE/ANIMAL melee damage.
    /// </summary>
    internal sealed class Line2NpcPlayerMeleeBridge : MonoBehaviour
    {
        // Same numbers as vanilla PlayerEquipment.DAMAGE_PLAYER_MULTIPLIER
        // and the 1.75 m client punch ray.
        private static readonly PlayerDamageMultiplier FistMultiplier =
            new PlayerDamageMultiplier(15f, 0.6f, 0.6f, 0.8f, 1.1f);
        private const float FistRange = 1.75f;
        private const float FistRadius = 0.15f;
        private const float WeaponRadius = 0.22f;

        private static readonly FieldInfo IsUsingField =
            typeof(UseableMelee).GetField("isUsing", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo StartedUseField =
            typeof(UseableMelee).GetField("startedUse", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo SwingModeField =
            typeof(UseableMelee).GetField("swingMode", BindingFlags.Instance | BindingFlags.NonPublic);

        private UseableMelee _tracked;
        private bool _wasUsing;
        private uint _lastStartedUse;
        private float _nextLogAt;

        private void OnEnable()
        {
            PlayerEquipment.OnPunch_Global += OnPunch;
            ProbeLogger.Log("NPC_MELEE_BRIDGE_READY: fists=hooked melee reflection=" +
                (IsUsingField != null && StartedUseField != null && SwingModeField != null));
        }

        private void OnDisable()
        {
            PlayerEquipment.OnPunch_Global -= OnPunch;
            _tracked = null;
        }

        private static bool LocalHostReady()
        {
            return Provider.isServer && !Dedicator.IsDedicatedServer &&
                   Provider.hasCheats && Level.isLoaded &&
                   (Provider.clients == null || Provider.clients.Count <= 1) &&
                   Player.player != null && Player.player.life != null &&
                   !Player.player.life.isDead && Player.player.equipment != null &&
                   Player.player.look != null;
        }

        // ---------- Fists ----------
        private void OnPunch(PlayerEquipment equipment, EPlayerPunch mode)
        {
            try
            {
                if (!LocalHostReady() || equipment == null ||
                    equipment != Player.player.equipment)
                    return;
                float times = OverkillTimes();
                Strike(FistRange, FistRadius, FistMultiplier, times, "fists");
            }
            catch (Exception ex) { LogError(ex); }
        }

        // ---------- Melee weapons ----------
        private void Update()
        {
            try
            {
                if (!LocalHostReady() || IsUsingField == null ||
                    StartedUseField == null || SwingModeField == null)
                {
                    _tracked = null;
                    return;
                }
                var melee = Player.player.equipment.useable as UseableMelee;
                if (melee == null)
                {
                    _tracked = null;
                    return;
                }
                bool isUsing = (bool)IsUsingField.GetValue(melee);
                uint startedUse = (uint)StartedUseField.GetValue(melee);
                if (!ReferenceEquals(melee, _tracked))
                {
                    // New weapon equipped: only start observing.
                    _tracked = melee;
                    _wasUsing = isUsing;
                    _lastStartedUse = startedUse;
                    return;
                }

                ItemMeleeAsset asset = Player.player.equipment.asset as ItemMeleeAsset;
                bool fired = false;
                if (asset != null && !asset.isRepair)
                {
                    // Non-repeated: vanilla fire() clears isUsing.
                    // Repeated (e.g. chainsaw): fire() restarts startedUse.
                    if (!asset.isRepeated)
                        fired = _wasUsing && !isUsing;
                    else
                        fired = _wasUsing && isUsing && startedUse != _lastStartedUse;
                }
                _wasUsing = isUsing;
                _lastStartedUse = startedUse;
                if (!fired || asset.playerDamageMultiplier == null ||
                    asset.range <= 0f || asset.range > 10f)
                    return;

                float times = OverkillTimes();
                if ((ESwingMode)SwingModeField.GetValue(melee) == ESwingMode.STRONG)
                    times *= asset.strength;
                float quality = Player.player.equipment.quality / 100f;
                times *= quality < 0.5f ? (0.5f + quality) : 1f;
                Strike(asset.range, WeaponRadius, asset.playerDamageMultiplier,
                    times, "melee " + asset.id);
            }
            catch (Exception ex) { LogError(ex); }
        }

        private static float OverkillTimes()
        {
            return 1f + Player.player.skills.mastery(
                (int)EPlayerSpeciality.OFFENSE, (int)EPlayerOffense.OVERKILL) * 0.5f;
        }

        /// <summary>
        /// Strike volume: a sphere swept from the eye along the aim, up to
        /// the weapon's range. The nearest live NPC hitbox it touches is the
        /// candidate; the shared server validator then rejects it if
        /// anything solid stands between attacker and that hitbox.
        /// </summary>
        private void Strike(float range, float radius, PlayerDamageMultiplier multiplier,
                            float times, string source)
        {
            Vector3 origin = Player.player.look.aim.position;
            Vector3 forward = Player.player.look.aim.forward;
            RaycastHit[] contacts = Physics.SphereCastAll(origin, radius, forward,
                range, RayMasks.ENTITY, QueryTriggerInteraction.Collide);
            if (contacts == null || contacts.Length == 0)
                return;

            Collider best = null;
            Vector3 bestPoint = Vector3.zero;
            float bestDistance = float.MaxValue;
            for (int i = 0; i < contacts.Length; i++)
            {
                Collider c = contacts[i].collider;
                if (c == null || c.GetComponent<Line2MobileNPCBodyHitbox>() == null)
                    continue;
                // distance 0 = already overlapping at the start: Unity gives
                // no contact point, so use the closest point of the box.
                Vector3 point = contacts[i].distance <= 0f
                    ? c.ClosestPoint(origin) : contacts[i].point;
                float d = Vector3.Distance(origin, point);
                if (d < bestDistance)
                {
                    bestDistance = d;
                    best = c;
                    bestPoint = point;
                }
            }
            if (best == null || bestDistance > range + radius)
                return;

            Transform realHit;
            float physicalDistance;
            string rejectReason;
            // Aim slightly inside the box so the validator's ray reaches it.
            Vector3 target = bestPoint + (best.bounds.center - bestPoint) * 0.1f;
            if (!Line2MobileNPCDamageBridge.TryResolvePhysicalServerHit(
                    origin, target, range + 1f, Player.player.transform,
                    out realHit, out physicalDistance, out rejectReason))
            {
                if (Time.time >= _nextLogAt)
                {
                    ProbeLogger.Log("NPC_MELEE_REJECTED: source=" + source +
                        " reason=" + rejectReason);
                    _nextLogAt = Time.time + 2f;
                }
                return;
            }

            Line2MobileNPCInjurySystem.BodyPart part;
            if (!Line2MobileNPCBodyHitbox.TryResolve(realHit, out part))
                return;
            float damage = multiplier.multiply(ToLimb(part)) * times;
            if (float.IsNaN(damage) || float.IsInfinity(damage) ||
                damage <= 0f || damage > 50000f)
                return;
            Collider hitCollider = realHit.GetComponent<Collider>();
            if (hitCollider == null) return;
            bool applied = Line2MobileNPCDamageBridge.TryApplyValidatedHitToPart(
                hitCollider, damage, part, false, false,
                Line2MobileNPCInjurySystem.BleedingSeverity.None,
                forward * damage, Player.player.transform);
            if (applied)
                ProbeLogger.Log("NPC_MELEE_DAMAGE: source=" + source + " part=" + part +
                    " damage=" + damage.ToString("F1"));
        }

        internal static ELimb ToLimb(Line2MobileNPCInjurySystem.BodyPart part)
        {
            switch (part)
            {
                case Line2MobileNPCInjurySystem.BodyPart.Head: return ELimb.SKULL;
                case Line2MobileNPCInjurySystem.BodyPart.LeftArm: return ELimb.LEFT_ARM;
                case Line2MobileNPCInjurySystem.BodyPart.RightArm: return ELimb.RIGHT_ARM;
                case Line2MobileNPCInjurySystem.BodyPart.LeftLeg: return ELimb.LEFT_LEG;
                case Line2MobileNPCInjurySystem.BodyPart.RightLeg: return ELimb.RIGHT_LEG;
                default: return ELimb.SPINE;
            }
        }

        private void LogError(Exception ex)
        {
            if (Time.time < _nextLogAt) return;
            ProbeLogger.Log("NPC_MELEE_UNAVAILABLE: " + ex.GetType().Name + " " + ex.Message);
            _nextLogAt = Time.time + 5f;
        }
    }
}
