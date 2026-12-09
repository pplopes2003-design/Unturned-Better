using System;
using SDG.Framework.Modules;
using SDG.Unturned;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Unturned2.Line2
{
    public sealed class Nexus : IModuleNexus
    {
        private GameObject _host;
        private bool _subscribed;

        public void initialize()
        {
            ProbeLogger.Log("Module initialized. Active scene=" + SceneManager.GetActiveScene().name);
            RepeatingBurstSelfTest.Run();
            NpcDecisionBrainSelfTest.Run();
            _host = new GameObject("Unturned2.Line2.Diagnostics");
            UnityEngine.Object.DontDestroyOnLoad(_host);
            _host.AddComponent<WorldScanner>();
            _host.AddComponent<LocalAiBridge>();
            _host.AddComponent<NpcApiDiscovery>();
            _host.AddComponent<ZombieTrackingProbe>();
            _host.AddComponent<ZombiePriorityVisionBridge>();
            _host.AddComponent<Line2ZombieGunshotSearchBridge>();
            _host.AddComponent<Line2ZombieNpcCombatBridge>();
            _host.AddComponent<Line2ZombieHordeBridge>();
            _host.AddComponent<NpcInstanceProbe>();
            _host.AddComponent<Line2AdminControl>();
            _host.AddComponent<GunApiDiscovery>();
            _host.AddComponent<SteamNpcPrototypeRuntime>();
            _host.AddComponent<Line2NpcPopulationDirector>();
            _host.AddComponent<Line2NpcEncounterDirector>();
            _host.AddComponent<Line2NpcInteractionUI>();
            _host.AddComponent<LiveNpcDecisionBridge>();
            _host.AddComponent<NpcAcousticSensorBridge>();
            _host.AddComponent<Line2NpcNativeGunHitBridge>();
            _host.AddComponent<Line2NpcPlayerMeleeBridge>();
            _host.AddComponent<Line2ThrowerAcidGrenadeBridge>();
            _host.AddComponent<Line2MobileNPCPlayerFootstepSensor>();
            _host.AddComponent<RepeatingBurstGameBridge>();
            Level.onLevelLoaded += OnLevelLoaded;
            _subscribed = true;
            ProbeLogger.Log("Diagnostics ready: F8 scans colliders, F9 probes AI Service, F10 inventories NPC APIs, F11 snapshots zombie movement, F12 samples NPC-like game objects, F7 opens local admin panel, F6 discovers firearm APIs. NPC prototype runtime opt-in via F7 and local cheats. Native NPC AI bridge polls localhost asynchronously. Legendary Eaglefire native BURST repeat adapter enabled in local singleplayer.");
        }

        private void OnLevelLoaded(int level)
        {
            ProbeLogger.Log("Level event=" + level + "; activeScene=" +
                            SceneManager.GetActiveScene().name + "; scanner waits for F8.");
        }

        public void shutdown()
        {
            if (_subscribed)
            {
                Level.onLevelLoaded -= OnLevelLoaded;
                _subscribed = false;
            }
            if (_host != null)
            {
                UnityEngine.Object.Destroy(_host);
                _host = null;
            }
            ProbeLogger.Log("Module shutdown.");
        }
    }
}
