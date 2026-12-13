////////////////////////////////////////////////////////////////////////////////////////
// This file is part of the U3 SDK: https://github.com/smartlydressedgames/u3-sdk/    //
// Please refer to the included LICENSE.txt for copyright notice and license details. //
////////////////////////////////////////////////////////////////////////////////////////
using SDG.NetPak;
using SDG.NetTransport;
using Steamworks;
using System.Collections.Generic;
using System.Drawing;
using UnityEngine;

namespace SDG.Unturned
{
	public delegate void WaveUpdated(bool newWaveReady, int newWaveIndex);

	public class ZombieManager : SteamCaller
	{
		public static AudioClip[] roars;
		public static AudioClip[] groans;
		public static AudioClip[] spits;

		public static AudioClip[] dl_attacks;
		public static AudioClip[] dl_deaths;
		public static AudioClip[] dl_enemy_spotted;
		public static AudioClip[] dl_taunt;

		private static ZombieManager manager;

		/// <summary>
		/// Exposed for Rocket transition to modules backwards compatibility.
		/// </summary>
		public static ZombieManager instance => manager;

		private static ZombieRegion[] _regions;
		public static ZombieRegion[] regions => _regions;
		internal static HashSet<int> regionsWithPlayers;
		
		private static Dictionary<string, double> cooldowns = new Dictionary<string, double>(System.StringComparer.InvariantCultureIgnoreCase);

		/// <summary>
		/// False if time since this was last called with same cooldownId is less than duration.
		/// True otherwise.
		/// </summary>
		public static bool CheckCustomCooldown(string cooldownId, double duration)
		{
			if (string.IsNullOrEmpty(cooldownId) || duration <= 0.0)
			{
				return false;
			}

			double now = Time.timeAsDouble;
			if (cooldowns.TryGetValue(cooldownId, out double lastRun) && now - lastRun < duration)
			{
				return false;
			}

			cooldowns[cooldownId] = now;
			return true;
		}

		public static int wanderingCount;
		private static int tickIndex;
		private static float nextMobileNPCTargetScan;
		private const float MOBILE_NPC_TARGET_SCAN_INTERVAL = 0.35f;
		private static bool hasWarnedMissingTickZombie;
		private static List<Zombie> _tickingZombies;
		public static List<Zombie> tickingZombies => _tickingZombies;

		public static List<Zombie> AllZombies
		{
			get;
			private set;
		}

		public static bool canSpareWanderer => wanderingCount < 8 && tickingZombies.Count < 50;

		private static byte respawnZombiesBound;
		private static float lastWave;

		private static bool _waveReady;
		public static bool waveReady => _waveReady;

		private static int _waveIndex;
		public static int waveIndex => _waveIndex;

		private static int _waveRemaining;
		public static int waveRemaining => _waveRemaining;

		private static float lastTick;

		public static WaveUpdated onWaveUpdated;

		public static void getZombiesInRadius(Vector3 center, float sqrRadius, List<Zombie> result)
		{
			if (regions == null)
			{
				return;
			}

			byte nav;
			if (!LevelNavigation.tryGetNavigation(center, out nav))
			{
				return;
			}

			if (regions[nav] == null || regions[nav].zombies == null)
			{
				return;
			}

			for (int index = 0; index < regions[nav].zombies.Count; index++)
			{
				Zombie zombie = regions[nav].zombies[index];

				if (zombie == null)
				{
					continue;
				}

				Vector3 offset = zombie.transform.position - center;

				if (offset.sqrMagnitude < sqrRadius)
				{
					result.Add(zombie);
				}
			}
		}

		[System.Obsolete]
		public void tellBeacon(CSteamID steamID, byte reference, bool hasBeacon)
		{
			ReceiveBeacon(reference, hasBeacon);
		}

		private static readonly ClientStaticMethod<byte, bool> SendBeacon = ClientStaticMethod<byte, bool>.Get(ReceiveBeacon);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER, legacyName = nameof(tellBeacon))]
		public static void ReceiveBeacon(byte reference, bool hasBeacon)
		{
			if (regions == null || reference >= regions.Length)
			{
				return;
			}

			if (!Provider.isServer)
			{
				if (!regions[reference].isNetworked)
				{
					return;
				}
			}

			regions[reference].hasBeacon = hasBeacon;
		}

		[System.Obsolete]
		public void tellWave(CSteamID steamID, bool newWaveReady, int newWave)
		{
			ReceiveWave(newWaveReady, newWave);
		}

		private static readonly ClientStaticMethod<bool, int> SendWave = ClientStaticMethod<bool, int>.Get(ReceiveWave);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER, legacyName = nameof(tellWave))]
		public static void ReceiveWave(bool newWaveReady, int newWave)
		{
			_waveReady = newWaveReady;
			_waveIndex = newWave;

			onWaveUpdated?.Invoke(waveReady, waveIndex);
		}

		[System.Obsolete]
		public void askWave(CSteamID steamID)
		{ }

		internal static void SendInitialGlobalState(SteamPlayer client)
		{
			if (Level.info.type == ELevelType.HORDE)
			{
				SendWave.Invoke(ENetReliability.Reliable, client.transportConnection, waveReady, waveIndex);
			}
		}

		[System.Obsolete]
		public void tellZombieAlive(CSteamID steamID, byte reference, ushort id, byte newType, byte newSpeciality, byte newShirt, byte newPants, byte newHat, byte newGear, Vector3 newPosition, byte newAngle)
		{
			ReceiveZombieAlive(reference, id, newType, newSpeciality, newShirt, newPants, newHat, newGear, newPosition, newAngle);
		}

		private static readonly ClientStaticMethod<byte, ushort, byte, byte, byte, byte, byte, byte, Vector3, byte> SendZombieAlive =
			ClientStaticMethod<byte, ushort, byte, byte, byte, byte, byte, byte, Vector3, byte>.Get(ReceiveZombieAlive);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER, legacyName = nameof(tellZombieAlive))]
		public static void ReceiveZombieAlive(byte reference, ushort id, byte newType, byte newSpeciality, byte newShirt, byte newPants, byte newHat, byte newGear, Vector3 newPosition, byte newAngle)
		{
			if (!Provider.isServer)
			{
				if (!regions[reference].isNetworked)
				{
					return;
				}
			}

			if (id >= regions[reference].zombies.Count)
			{
				return;
			}

			regions[reference].zombies[id].tellAlive(newType, newSpeciality, newShirt, newPants, newHat, newGear, newPosition, newAngle);
		}

		[System.Obsolete]
		public void tellZombieDead(CSteamID steamID, byte reference, ushort id, Vector3 newRagdoll, byte newRagdollEffect)
		{
			ReceiveZombieDead(reference, id, newRagdoll, (ERagdollEffect) newRagdollEffect);
		}

		private static readonly ClientStaticMethod<byte, ushort, Vector3, ERagdollEffect> SendZombieDead =
			ClientStaticMethod<byte, ushort, Vector3, ERagdollEffect>.Get(ReceiveZombieDead);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER, legacyName = nameof(tellZombieDead))]
		public static void ReceiveZombieDead(byte reference, ushort id, Vector3 newRagdoll, ERagdollEffect newRagdollEffect)
		{
			if (!Provider.isServer)
			{
				if (!regions[reference].isNetworked)
				{
					return;
				}
			}

			if (id >= regions[reference].zombies.Count)
			{
				return;
			}

			regions[reference].zombies[id].tellDead(newRagdoll, newRagdollEffect);
		}

		private static uint seq;

		[System.Obsolete]
		public void tellZombieStates(CSteamID steamID)
		{ }

		private static readonly ClientStaticMethod SendZombieStates = ClientStaticMethod.Get(ReceiveZombieStates);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER)]
		public static void ReceiveZombieStates(in ClientInvocationContext context)
		{
			NetPakReader reader = context.reader;

			byte reference;
			reader.ReadUInt8(out reference);
			if (reference >= regions.Length)
			{
				context.IndexOutOfRange(nameof(reference), reference, regions.Length);
				return;
			}

			if (!Provider.isServer)
			{
				if (!regions[reference].isNetworked)
				{
					context.LogWarning($"region {reference} not received yet");
					return;
				}
			}

			uint newSeq;
			reader.ReadUInt32(out newSeq);
			if (newSeq <= seq)
			{
				context.LogWarning($"sequence {newSeq} older than {seq}");
				return;
			}
			seq = newSeq;

			ushort count;
			reader.ReadUInt16(out count);
			if (count < 1)
			{
				context.LogWarning($"empty");
				return;
			}

			for (ushort index = 0; index < count; ++index)
			{
				ushort zombieIndex;
				reader.ReadUInt16(out zombieIndex);
				Vector3 position;
				reader.ReadClampedVector3(out position);
				float yaw;
				reader.ReadDegrees(out yaw);

				if (zombieIndex >= regions[reference].zombies.Count)
				{
					context.IndexOutOfRange(nameof(zombieIndex), zombieIndex, regions[reference].zombies.Count);
					continue;
				}

				regions[reference].zombies[zombieIndex].tellState(position, yaw);
			}
		}

		[System.Obsolete]
		public void tellZombieSpeciality(CSteamID steamID, byte reference, ushort id, byte speciality)
		{
			ReceiveZombieSpeciality(reference, id, (EZombieSpeciality) speciality);
		}

		private static readonly ClientStaticMethod<byte, ushort, EZombieSpeciality> SendZombieSpeciality =
			ClientStaticMethod<byte, ushort, EZombieSpeciality>.Get(ReceiveZombieSpeciality);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER, legacyName = nameof(tellZombieSpeciality))]
		public static void ReceiveZombieSpeciality(byte reference, ushort id, EZombieSpeciality speciality)
		{
			if (!Provider.isServer)
			{
				if (!regions[reference].isNetworked)
				{
					return;
				}
			}

			if (id >= regions[reference].zombies.Count)
			{
				return;
			}

			regions[reference].zombies[id].tellSpeciality(speciality);
		}

		[System.Obsolete]
		public void askZombieThrow(CSteamID steamID, byte reference, ushort id)
		{
			ReceiveZombieThrow(reference, id);
		}

		private static readonly ClientStaticMethod<byte, ushort> SendZombieThrow = ClientStaticMethod<byte, ushort>.Get(ReceiveZombieThrow);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER, legacyName = nameof(askZombieThrow))]
		public static void ReceiveZombieThrow(byte reference, ushort id)
		{
			if (!Provider.isServer)
			{
				if (!regions[reference].isNetworked)
				{
					return;
				}
			}

			if (id >= regions[reference].zombies.Count)
			{
				return;
			}

			regions[reference].zombies[id].askThrow();
		}

		[System.Obsolete]
		public void askZombieBoulder(CSteamID steamID, byte reference, ushort id, Vector3 origin, Vector3 direction)
		{
			ReceiveZombieBoulder(reference, id, origin, direction);
		}

		private static readonly ClientStaticMethod<byte, ushort, Vector3, Vector3> SendZombieBoulder = ClientStaticMethod<byte, ushort, Vector3, Vector3>.Get(ReceiveZombieBoulder);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER, legacyName = nameof(askZombieBoulder))]
		public static void ReceiveZombieBoulder(byte reference, ushort id, Vector3 origin, [NetPakNormal] Vector3 direction)
		{
			if (!Provider.isServer)
			{
				if (!regions[reference].isNetworked)
				{
					return;
				}
			}

			if (id >= regions[reference].zombies.Count)
			{
				return;
			}

			regions[reference].zombies[id].askBoulder(origin, direction);
		}

		[System.Obsolete]
		public void askZombieSpit(CSteamID steamID, byte reference, ushort id)
		{
			ReceiveZombieSpit(reference, id);
		}

		private static readonly ClientStaticMethod<byte, ushort> SendZombieSpit = ClientStaticMethod<byte, ushort>.Get(ReceiveZombieSpit);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER, legacyName = nameof(askZombieSpit))]
		public static void ReceiveZombieSpit(byte reference, ushort id)
		{
			if (!Provider.isServer)
			{
				if (!regions[reference].isNetworked)
				{
					return;
				}
			}

			if (id >= regions[reference].zombies.Count)
			{
				return;
			}

			regions[reference].zombies[id].askSpit();
		}

		[System.Obsolete]
		public void askZombieCharge(CSteamID steamID, byte reference, ushort id)
		{
			ReceiveZombieCharge(reference, id);
		}

		private static readonly ClientStaticMethod<byte, ushort> SendZombieCharge = ClientStaticMethod<byte, ushort>.Get(ReceiveZombieCharge);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER, legacyName = nameof(askZombieCharge))]
		public static void ReceiveZombieCharge(byte reference, ushort id)
		{
			if (!Provider.isServer)
			{
				if (!regions[reference].isNetworked)
				{
					return;
				}
			}

			if (id >= regions[reference].zombies.Count)
			{
				return;
			}

			regions[reference].zombies[id].askCharge();
		}

		[System.Obsolete]
		public void askZombieStomp(CSteamID steamID, byte reference, ushort id)
		{
			ReceiveZombieStomp(reference, id);
		}

		private static readonly ClientStaticMethod<byte, ushort> SendZombieStomp = ClientStaticMethod<byte, ushort>.Get(ReceiveZombieStomp);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER, legacyName = nameof(askZombieStomp))]
		public static void ReceiveZombieStomp(byte reference, ushort id)
		{
			if (!Provider.isServer)
			{
				if (!regions[reference].isNetworked)
				{
					return;
				}
			}

			if (id >= regions[reference].zombies.Count)
			{
				return;
			}

			regions[reference].zombies[id].askStomp();
		}

		[System.Obsolete]
		public void askZombieBreath(CSteamID steamID, byte reference, ushort id)
		{
			ReceiveZombieBreath(reference, id);
		}

		private static readonly ClientStaticMethod<byte, ushort> SendZombieBreath = ClientStaticMethod<byte, ushort>.Get(ReceiveZombieBreath);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER, legacyName = nameof(askZombieBreath))]
		public static void ReceiveZombieBreath(byte reference, ushort id)
		{
			if (!Provider.isServer)
			{
				if (!regions[reference].isNetworked)
				{
					return;
				}
			}

			if (id >= regions[reference].zombies.Count)
			{
				return;
			}

			regions[reference].zombies[id].askBreath();
		}

		[System.Obsolete]
		public void askZombieAcid(CSteamID steamID, byte reference, ushort id, Vector3 origin, Vector3 direction)
		{
			ReceiveZombieAcid(reference, id, origin, direction);
		}

		private static readonly ClientStaticMethod<byte, ushort, Vector3, Vector3> SendZombieAcid = ClientStaticMethod<byte, ushort, Vector3, Vector3>.Get(ReceiveZombieAcid);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER, legacyName = nameof(askZombieAcid))]
		public static void ReceiveZombieAcid(byte reference, ushort id, Vector3 origin, [NetPakNormal] Vector3 direction)
		{
			if (!Provider.isServer)
			{
				if (!regions[reference].isNetworked)
				{
					return;
				}
			}

			if (id >= regions[reference].zombies.Count)
			{
				return;
			}

			regions[reference].zombies[id].askAcid(origin, direction);
		}

		[System.Obsolete]
		public void askZombieSpark(CSteamID steamID, byte reference, ushort id, Vector3 target)
		{
			ReceiveZombieSpark(reference, id, target);
		}

		private static readonly ClientStaticMethod<byte, ushort, Vector3> SendZombieSpark = ClientStaticMethod<byte, ushort, Vector3>.Get(ReceiveZombieSpark);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER, legacyName = nameof(askZombieSpark))]
		public static void ReceiveZombieSpark(byte reference, ushort id, Vector3 target)
		{
			if (!Provider.isServer)
			{
				if (!regions[reference].isNetworked)
				{
					return;
				}
			}

			if (id >= regions[reference].zombies.Count)
			{
				return;
			}

			regions[reference].zombies[id].askSpark(target);
		}

		[System.Obsolete]
		public void askZombieAttack(CSteamID steamID, byte reference, ushort id, byte attack)
		{
			ReceiveZombieAttack(reference, id, attack);
		}

		private static readonly ClientStaticMethod<byte, ushort, byte> SendZombieAttack = ClientStaticMethod<byte, ushort, byte>.Get(ReceiveZombieAttack);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER, legacyName = nameof(askZombieAttack))]
		public static void ReceiveZombieAttack(byte reference, ushort id, byte attack)
		{
			if (!Provider.isServer)
			{
				if (!regions[reference].isNetworked)
				{
					return;
				}
			}

			if (id >= regions[reference].zombies.Count)
			{
				return;
			}

			regions[reference].zombies[id].askAttack(attack);
		}

		[System.Obsolete]
		public void askZombieStartle(CSteamID steamID, byte reference, ushort id, byte startle)
		{
			ReceiveZombieStartle(reference, id, startle);
		}

		private static readonly ClientStaticMethod<byte, ushort, byte> SendZombieStartle = ClientStaticMethod<byte, ushort, byte>.Get(ReceiveZombieStartle);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER, legacyName = nameof(askZombieStartle))]
		public static void ReceiveZombieStartle(byte reference, ushort id, byte startle)
		{
			if (!Provider.isServer)
			{
				if (!regions[reference].isNetworked)
				{
					return;
				}
			}

			if (id >= regions[reference].zombies.Count)
			{
				return;
			}

			regions[reference].zombies[id].askStartle(startle);
		}

		[System.Obsolete]
		public void askZombieStun(CSteamID steamID, byte reference, ushort id, byte stun)
		{
			ReceiveZombieStun(reference, id, stun);
		}

		private static readonly ClientStaticMethod<byte, ushort, byte> SendZombieStun = ClientStaticMethod<byte, ushort, byte>.Get(ReceiveZombieStun);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER, legacyName = nameof(askZombieStun))]
		public static void ReceiveZombieStun(byte reference, ushort id, byte stun)
		{
			if (!Provider.isServer)
			{
				if (!regions[reference].isNetworked)
				{
					return;
				}
			}

			if (id >= regions[reference].zombies.Count)
			{
				return;
			}

			regions[reference].zombies[id].askStun(stun);
		}

		[System.Obsolete]
		public void tellZombies(CSteamID steamID)
		{ }

		private static readonly ClientStaticMethod SendZombies = ClientStaticMethod.Get(ReceiveZombies);
		[SteamCall(ESteamCallValidation.ONLY_FROM_SERVER)]
		public static void ReceiveZombies(in ClientInvocationContext context)
		{
			NetPakReader reader = context.reader;
			byte reference;
			reader.ReadUInt8(out reference);
			if (regions[reference].isNetworked)
			{
				return;
			}

			regions[reference].isNetworked = true;

			bool hasBeacon;
			reader.ReadBit(out hasBeacon);
			ushort count;
			reader.ReadUInt16(out count);
			for (ushort index = 0; index < count; ++index)
			{
				byte type;
				reader.ReadUInt8(out type);
				byte speciality;
				reader.ReadUInt8(out speciality);
				byte shirt;
				reader.ReadUInt8(out shirt);
				byte pants;
				reader.ReadUInt8(out pants);
				byte hat;
				reader.ReadUInt8(out hat);
				byte gear;
				reader.ReadUInt8(out gear);
				byte move;
				reader.ReadUInt8(out move);
				byte idle;
				reader.ReadUInt8(out idle);
				Vector3 position;
				reader.ReadClampedVector3(out position);
				float yaw;
				reader.ReadDegrees(out yaw);
				bool isDead;
				reader.ReadBit(out isDead);

				manager.addZombie(reference, type, speciality, shirt, pants, hat, gear, move, idle, position, yaw, isDead);
			}

			regions[reference].hasBeacon = hasBeacon;
		}

		[System.Obsolete]
		public void askZombies(CSteamID steamID, byte bound)
		{ }

		private void SendZombiesToPlayer(ITransportConnection transportConnection, byte bound)
		{
			SendZombies.Invoke(ENetReliability.Reliable, transportConnection, SendZombies_Write, bound);
		}

		private static void SendZombies_Write(NetPakWriter writer, byte bound)
		{
			ZombieRegion region = regions[bound];
			writer.WriteUInt8(bound);
			writer.WriteBit(region.hasBeacon);
			writer.WriteUInt16((ushort) region.zombies.Count);
			for (ushort index = 0; index < region.zombies.Count; ++index)
			{
				Zombie zombie = region.zombies[index];
				writer.WriteUInt8(zombie.type);
				writer.WriteUInt8((byte) zombie.speciality);
				writer.WriteUInt8(zombie.shirt);
				writer.WriteUInt8(zombie.pants);
				writer.WriteUInt8(zombie.hat);
				writer.WriteUInt8(zombie.gear);
				writer.WriteUInt8(zombie.move);
				writer.WriteUInt8(zombie.idle);
				writer.WriteClampedVector3(zombie.transform.position);
				writer.WriteDegrees(zombie.transform.eulerAngles.y);
				writer.WriteBit(zombie.isDead);
			}
		}

		public static void sendZombieAlive(Zombie zombie, byte newType, byte newSpeciality, byte newShirt, byte newPants, byte newHat, byte newGear, Vector3 newPosition, byte newAngle)
		{
			SendZombieAlive.InvokeAndLoopback(ENetReliability.Reliable, GatherRemoteClientConnections(zombie.bound), zombie.bound, zombie.id, newType, newSpeciality, newShirt, newPants, newHat, newGear, newPosition, newAngle);

			regions[zombie.bound].onZombieLifeUpdated?.Invoke(zombie);
		}

		public static void sendZombieDead(Zombie zombie, Vector3 newRagdoll, ERagdollEffect newRagdollEffect = ERagdollEffect.None)
		{
			SendZombieDead.InvokeAndLoopback(ENetReliability.Reliable, GatherRemoteClientConnections(zombie.bound), zombie.bound, zombie.id, newRagdoll, newRagdollEffect);

			regions[zombie.bound].onZombieLifeUpdated?.Invoke(zombie);
		}

		public static void sendZombieSpeciality(Zombie zombie, EZombieSpeciality speciality)
		{
			SendZombieSpeciality.InvokeAndLoopback(ENetReliability.Unreliable, GatherRemoteClientConnections(zombie.bound), zombie.bound, zombie.id, speciality);
		}

		public static void sendZombieThrow(Zombie zombie)
		{
			SendZombieThrow.InvokeAndLoopback(ENetReliability.Unreliable, GatherRemoteClientConnections(zombie.bound), zombie.bound, zombie.id);
		}

		public static void sendZombieSpit(Zombie zombie)
		{
			SendZombieSpit.InvokeAndLoopback(ENetReliability.Unreliable, GatherRemoteClientConnections(zombie.bound), zombie.bound, zombie.id);
		}

		public static void sendZombieCharge(Zombie zombie)
		{
			SendZombieCharge.InvokeAndLoopback(ENetReliability.Unreliable, GatherRemoteClientConnections(zombie.bound), zombie.bound, zombie.id);
		}

		public static void sendZombieStomp(Zombie zombie)
		{
			SendZombieStomp.InvokeAndLoopback(ENetReliability.Unreliable, GatherRemoteClientConnections(zombie.bound), zombie.bound, zombie.id);
		}

		public static void sendZombieBreath(Zombie zombie)
		{
			SendZombieBreath.InvokeAndLoopback(ENetReliability.Unreliable, GatherRemoteClientConnections(zombie.bound), zombie.bound, zombie.id);
		}

		public static void sendZombieBoulder(Zombie zombie, Vector3 origin, Vector3 direction)
		{
			SendZombieBoulder.InvokeAndLoopback(ENetReliability.Unreliable, GatherRemoteClientConnections(zombie.bound), zombie.bound, zombie.id, origin, direction);
		}

		public static void sendZombieAcid(Zombie zombie, Vector3 origin, Vector3 direction)
		{
			SendZombieAcid.InvokeAndLoopback(ENetReliability.Unreliable, GatherRemoteClientConnections(zombie.bound), zombie.bound, zombie.id, origin, direction);
		}

		public static void sendZombieSpark(Zombie zombie, Vector3 target)
		{
			SendZombieSpark.Invoke(ENetReliability.Unreliable, GatherClientConnections(zombie.bound), zombie.bound, zombie.id, target);
		}

		public static void sendZombieAttack(Zombie zombie, byte attack)
		{
			SendZombieAttack.InvokeAndLoopback(ENetReliability.Unreliable, GatherRemoteClientConnections(zombie.bound), zombie.bound, zombie.id, attack);
		}

		public static void sendZombieStartle(Zombie zombie, byte startle)
		{
			SendZombieStartle.InvokeAndLoopback(ENetReliability.Unreliable, GatherRemoteClientConnections(zombie.bound), zombie.bound, zombie.id, startle);
		}

		public static void sendZombieStun(Zombie zombie, byte stun)
		{
			SendZombieStun.InvokeAndLoopback(ENetReliability.Unreliable, GatherRemoteClientConnections(zombie.bound), zombie.bound, zombie.id, stun);
		}

		public static void dropLoot(Zombie zombie)
		{
			int drops;
			if (zombie.isBoss || zombie.speciality == EZombieSpeciality.BOSS_ALL)
			{
				drops = Random.Range((int) Provider.modeConfigData.Zombies.Min_Boss_Drops, (int) Provider.modeConfigData.Zombies.Max_Boss_Drops + 1);
			}
			else if (zombie.isMega)
			{
				drops = Random.Range((int) Provider.modeConfigData.Zombies.Min_Mega_Drops, (int) Provider.modeConfigData.Zombies.Max_Mega_Drops + 1);
			}
			else
			{
				drops = Random.Range((int) Provider.modeConfigData.Zombies.Min_Drops, (int) Provider.modeConfigData.Zombies.Max_Drops + 1);
			}
			// Prevent players from crashing themselves with huge numbers of items.
			drops = Mathf.Clamp(drops, 0, 100);

			if (LevelZombies.tables[zombie.type].isMega)
			{
				regions[zombie.bound].lastMega = Time.realtimeSinceStartup;
				regions[zombie.bound].hasMega = false;
			}

			if (drops > 1 || Random.value < Provider.modeConfigData.Zombies.Loot_Chance)
			{
				if (LevelZombies.tables[zombie.type].lootID != 0)
				{
					for (int drop = 0; drop < drops; drop++)
					{
						ushort id = SpawnTableTool.ResolveLegacyId(LevelZombies.tables[zombie.type].lootID, EAssetType.ITEM, OnGetZombieLootSpawnTableErrorContext);

						if (id != 0)
						{
							Item item = new Item(id, EItemOrigin.WORLD);
							ItemManager.dropItem(item, zombie.transform.position, false, Dedicator.IsDedicatedServer, true);
						}
					}
				}
				else if (LevelZombies.tables[zombie.type].lootIndex < LevelItems.tables.Count)
				{
					for (int drop = 0; drop < drops; drop++)
					{
						ushort id = LevelItems.getItem(LevelZombies.tables[zombie.type].lootIndex);

						if (id != 0)
						{
							Item item = new Item(id, EItemOrigin.WORLD);
							ItemManager.dropItem(item, zombie.transform.position, false, Dedicator.IsDedicatedServer, true);
						}
					}
				}
			}
		}

		private static string OnGetZombieLootSpawnTableErrorContext()
		{
			return "zombie loot";
		}

		private static StaticResourceRef<GameObject> dedicatedZombiePrefab = new StaticResourceRef<GameObject>("Characters/Zombie_Dedicated");
		private static StaticResourceRef<GameObject> serverZombiePrefab = new StaticResourceRef<GameObject>("Characters/Zombie_Server");
		private static StaticResourceRef<GameObject> clientZombiePrefab = new StaticResourceRef<GameObject>("Characters/Zombie_Client");

		public void addZombie(byte bound, byte type, byte speciality, byte shirt, byte pants, byte hat, byte gear, byte move, byte idle, Vector3 position, float angle, bool isDead)
		{
			Quaternion rotation = Quaternion.Euler(0, angle, 0);

			GameObject zombiePrefab;
			if (Dedicator.IsDedicatedServer)
			{
				zombiePrefab = dedicatedZombiePrefab;
			}
			else if (Provider.isServer)
			{
				zombiePrefab = serverZombiePrefab;
			}
			else
			{
				zombiePrefab = clientZombiePrefab;
			}

			GameObject zombieGameObject = Instantiate(zombiePrefab, position, rotation);
			zombieGameObject.name = "Zombie";

			Zombie character = zombieGameObject.GetComponent<Zombie>();
			character.id = (ushort) regions[bound].zombies.Count;
			character.speciality = (EZombieSpeciality) speciality;
			character.bound = bound;
			character.zombieRegion = regions[bound];
			character.type = type;
			character.shirt = shirt;
			character.pants = pants;
			character.hat = hat;
			character.gear = gear;
			character.move = move;
			character.idle = idle;
			character.isDead = isDead;
			character.init();

			regions[bound].zombies.Add(character);
			AllZombies.Add(character);
		}

		public static Zombie getZombie(Vector3 point, ushort id)
		{
			byte bound;

			if (LevelNavigation.tryGetBounds(point, out bound))
			{
				if (id >= regions[bound].zombies.Count)
				{
					return null;
				}

				if (regions[bound].zombies[id].isDead)
				{
					return null;
				}

				return regions[bound].zombies[id];
			}

			return null;
		}

		/// <summary>
		/// Find difficulty asset (if valid) for navigation bound index.
		/// </summary>
		public static ZombieDifficultyAsset getDifficultyInBound(byte bound)
		{
			if (bound < LevelNavigation.flagData.Count)
			{
				return LevelNavigation.flagData[bound].resolveDifficulty();
			}
			else
			{
				return null;
			}
		}

		/// <summary>
		/// Allows level to override whether per-table or per-navmesh difficulty asset takes priority.
		/// </summary>
		public static ZombieDifficultyAsset GetDifficultyInBoundForTable(byte bound, ZombieTable table, bool forSpawnOverrides)
		{
			ZombieDifficultyAsset result;

			switch (Level.getAsset()?.ZombieDifficultyAssetPrioritization ?? EZombieDifficultyAssetPrioritization.NavmeshOverridesTable)
			{
				default:
				case EZombieDifficultyAssetPrioritization.NavmeshOverridesTable:
				{
					result = getDifficultyInBound(bound);
					if (result == null || (forSpawnOverrides && !result.Overrides_Spawn_Chance))
					{
						result = table.resolveDifficulty();
					}

					break;
				}

				case EZombieDifficultyAssetPrioritization.TableOverridesNavmesh:
				{
					result = table.resolveDifficulty();
					if (result == null || (forSpawnOverrides && !result.Overrides_Spawn_Chance))
					{
						result = getDifficultyInBound(bound);
					}

					break;
				}
			}

			return result;
		}

		/// <summary>
		/// Could potentially be reused generically.
		/// </summary>
		private class ZombieSpecialityWeightedRandom : System.Collections.Generic.IComparer<ZombieSpecialityWeightedRandom.Entry>
		{
			public struct Entry
			{
				public EZombieSpeciality value;
				public float weight;

				public Entry(EZombieSpeciality value, float weight)
				{
					this.value = value;
					this.weight = weight;
				}
			}

			private List<Entry> entries;
			public float totalWeight
			{
				get;
				private set;
			}

			public void clear()
			{
				entries.Clear();
				totalWeight = 0.0f;
			}

			public void add(EZombieSpeciality value, float weight)
			{
				weight = Mathf.Max(weight, 0.0f);
				Entry entry = new Entry(value, weight);
				int index = entries.BinarySearch(entry, this);
				if (index < 0)
				{
					index = ~index;
				}
				entries.Insert(index, entry);
				totalWeight += weight;
			}

			public EZombieSpeciality get()
			{
				if (entries.Count < 1)
				{
					// List is empty.
					return default;
				}

				float random = Random.value * totalWeight;

				foreach (Entry entry in entries)
				{
					if (random < entry.weight)
					{
						return entry.value;
					}

					// e.g. [0] is 10, [1] is 5, and random is 12
					// subtract 10 so random is 2 and will select [1]
					random -= entry.weight;
				}

				// Maybe edge case with small numbers at end of list? Default to highest weight.
				return entries[0].value;
			}

			public void log()
			{
				UnturnedLog.info("Entries: {0} Total Weight: {1}", entries.Count, totalWeight);
				foreach (Entry x in entries)
				{
					UnturnedLog.info("{0}: {1}", x.value, x.weight);
				}
			}

			public int Compare(Entry lhs, Entry rhs)
			{
				// Default CompareTo uses less than, so we negate to put highest weights at the front of the list.
				return -lhs.weight.CompareTo(rhs.weight);
			}

			public ZombieSpecialityWeightedRandom()
			{
				entries = new List<Entry>();
				totalWeight = 0.0f;
			}
		}

		private static ZombieSpecialityWeightedRandom zombieSpecialityTable = new ZombieSpecialityWeightedRandom();

		private static EZombieSpeciality generateZombieSpeciality(byte bound, ZombieTable table)
		{
			zombieSpecialityTable.clear();

			ZombieDifficultyAsset asset = GetDifficultyInBoundForTable(bound, table, true);
			if (asset != null && asset.Overrides_Spawn_Chance)
			{
				zombieSpecialityTable.add(EZombieSpeciality.CRAWLER, asset.Crawler_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.SPRINTER, asset.Sprinter_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.FLANKER_FRIENDLY, asset.Flanker_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.BURNER, asset.Burner_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.ACID, asset.Acid_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.BOSS_ELECTRIC, asset.Boss_Electric_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.BOSS_WIND, asset.Boss_Wind_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.BOSS_FIRE, asset.Boss_Fire_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.SPIRIT, asset.Spirit_Chance);

				// Check Level isLoaded otherwise lighting day/night might not have loaded yet.
				// Only spawn volatiles at nighttime, otherwise they explode immediately.
				if (Level.isLoaded && LightingManager.isNighttime)
				{
					zombieSpecialityTable.add(EZombieSpeciality.DL_RED_VOLATILE, asset.DL_Red_Volatile_Chance);
					zombieSpecialityTable.add(EZombieSpeciality.DL_BLUE_VOLATILE, asset.DL_Blue_Volatile_Chance);
				}

				zombieSpecialityTable.add(EZombieSpeciality.BOSS_ELVER_STOMPER, asset.Boss_Elver_Stomper_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.BOSS_KUWAIT, asset.Boss_Kuwait_Chance);
			}
			else
			{
				zombieSpecialityTable.add(EZombieSpeciality.CRAWLER, Provider.modeConfigData.Zombies.Crawler_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.SPRINTER, Provider.modeConfigData.Zombies.Sprinter_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.FLANKER_FRIENDLY, Provider.modeConfigData.Zombies.Flanker_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.BURNER, Provider.modeConfigData.Zombies.Burner_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.ACID, Provider.modeConfigData.Zombies.Acid_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.BOSS_ELECTRIC, Provider.modeConfigData.Zombies.Boss_Electric_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.BOSS_WIND, Provider.modeConfigData.Zombies.Boss_Wind_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.BOSS_FIRE, Provider.modeConfigData.Zombies.Boss_Fire_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.SPIRIT, Provider.modeConfigData.Zombies.Spirit_Chance);

				// Check Level isLoaded otherwise lighting day/night might not have loaded yet.
				// Only spawn volatiles at nighttime, otherwise they explode immediately.
				if (Level.isLoaded && LightingManager.isNighttime)
				{
					zombieSpecialityTable.add(EZombieSpeciality.DL_RED_VOLATILE, Provider.modeConfigData.Zombies.DL_Red_Volatile_Chance);
					zombieSpecialityTable.add(EZombieSpeciality.DL_BLUE_VOLATILE, Provider.modeConfigData.Zombies.DL_Blue_Volatile_Chance);
				}

				zombieSpecialityTable.add(EZombieSpeciality.BOSS_ELVER_STOMPER, Provider.modeConfigData.Zombies.Boss_Elver_Stomper_Chance);
				zombieSpecialityTable.add(EZombieSpeciality.BOSS_KUWAIT, Provider.modeConfigData.Zombies.Boss_Kuwait_Chance);
			}

			// Not ideal, but many configurations exist assuming normal is the default with all chances adding up to 100%.
			zombieSpecialityTable.add(EZombieSpeciality.NORMAL, 1.0f - zombieSpecialityTable.totalWeight);

			return zombieSpecialityTable.get();
		}

		/// <summary>
		/// When zombie falls outside the map it needs a replacement spawnpoint within the same navmesh area.
		/// </summary>
		private static ZombieSpawnpoint getReplacementSpawnpointInBound(byte bound)
		{
			if (bound < LevelZombies.zombies.Length) // Should always be valid, but just in case...
			{
				List<ZombieSpawnpoint> eligibleSpawnpoints = LevelZombies.zombies[bound];
				if (eligibleSpawnpoints.Count > 0) // Should have been >0 to spawn a zombie in the first place, but just in case...
				{
					int randomIndex = Random.Range(0, eligibleSpawnpoints.Count);
					return eligibleSpawnpoints[randomIndex];
				}
				else
				{
					UnturnedLog.warn("Unable to replace zombie because spawns are empty in bound {0}", bound);
				}
			}
			else
			{
				UnturnedLog.warn("Unable to replace zombie because bound {0} is out of range", bound);
			}

			return null;
		}

		/// <summary>
		/// Find replacement spawnpoint for a zombie and teleport it there.
		/// </summary>
		public static void teleportZombieBackIntoMap(Zombie zombie)
		{
			ZombieSpawnpoint spawnpoint = getReplacementSpawnpointInBound(zombie.bound);
			if (spawnpoint != null)
			{
				EffectAsset souls_1 = Souls_1_Ref.Find();
				if (souls_1 != null)
				{
					TriggerEffectParameters triggerEffectParameters = new TriggerEffectParameters(souls_1);
					triggerEffectParameters.relevantDistance = 16.0f;
					triggerEffectParameters.position = zombie.transform.position + Vector3.up;
					EffectManager.triggerEffect(triggerEffectParameters);
				}

				Vector3 position = spawnpoint.point + Vector3.up;
				zombie.transform.position = position;
			}
		}

		internal static readonly AssetReference<EffectAsset> Souls_1_Ref = new AssetReference<EffectAsset>("c17b00f2a58646c8a9ea728f6d72e54e"); // (125)

		public void generateZombies(byte bound)
		{
			if (LevelNavigation.bounds.Count == 0 || LevelZombies.zombies.Length == 0 || LevelNavigation.bounds.Count != LevelZombies.zombies.Length)
			{
				return;
			}

			List<ZombieSpawnpoint> levelSpawnpoints = LevelZombies.zombies[bound];
			if (levelSpawnpoints.Count > 0)
			{
				ZombieRegion region = regions[bound];
				region.alive = 0;

				List<ZombieSpawnpoint> eligibleSpawnpoints = new List<ZombieSpawnpoint>();
				foreach (ZombieSpawnpoint spawnpoint in levelSpawnpoints)
				{
					if (SafezoneManager.checkPointValid(spawnpoint.point))
					{
						eligibleSpawnpoints.Add(spawnpoint);
					}
				}

				int regionMaxZombies;
				int regionMaxBossZombies;
				if (Level.info.type == ELevelType.HORDE)
				{
					regionMaxZombies = 40;
					regionMaxBossZombies = -1;
				}
				else
				{
					int serverMaxZombies = Mathf.CeilToInt(levelSpawnpoints.Count * Provider.modeConfigData.Zombies.Spawn_Chance);
					int flagMaxZombies = LevelNavigation.flagData[bound].maxZombies;
					regionMaxZombies = Mathf.Min(flagMaxZombies, serverMaxZombies);
					// Larger ambient hordes need a viable regional population.
					// Raise the initial survival population only where the map
					// already authors enough valid spawnpoints. Never duplicate a
					// spawnpoint or override a disabled zombie-spawn region.
					if (UseExtraZombiePopulation
						&& Level.info.type == ELevelType.SURVIVAL
						&& LevelNavigation.flagData[bound].spawnZombies
						&& regionMaxZombies > 0)
					{
						int hordeCapacity = Mathf.Min(eligibleSpawnpoints.Count,
							LightingManager.isFullMoon ? 40 : 30);
						regionMaxZombies = Mathf.Max(regionMaxZombies, hordeCapacity);
					}
					regionMaxBossZombies = LevelNavigation.flagData[bound].maxBossZombies;
				}

				while (eligibleSpawnpoints.Count > 0 && region.zombies.Count < regionMaxZombies)
				{
					int randomSpawnpointIndex = Random.Range(0, eligibleSpawnpoints.Count);
					ZombieSpawnpoint spawn = eligibleSpawnpoints[randomSpawnpointIndex];
					eligibleSpawnpoints.RemoveAt(randomSpawnpointIndex);

					byte spawnType = spawn.type;
					ZombieTable table = LevelZombies.tables[spawnType];

					if (canRegionSpawnZombiesFromTable(region, table))
					{
						EZombieSpeciality speciality = EZombieSpeciality.NORMAL;

						if (table.isMega)
						{
							region.lastMega = Time.realtimeSinceStartup;
							region.hasMega = true;

							speciality = EZombieSpeciality.MEGA;
						}
						else if (Level.info.type == ELevelType.SURVIVAL)
						{
							speciality = generateZombieSpeciality(bound, table);
						}

						if (regionMaxBossZombies >= 0 && speciality.IsBoss() && region.aliveBossZombieCount >= regionMaxBossZombies)
						{
							// Reached max boss zombie limit.
							continue;
						}

						if (region.hasBeacon)
						{
							BeaconManager.checkBeacon(bound).spawnRemaining();
						}

						byte shirt = 255;
						if (table.slots[0].table.Count > 0 && Random.value < table.slots[0].chance)
						{
							shirt = (byte) Random.Range(0, table.slots[0].table.Count);
						}

						byte pants = 255;
						if (table.slots[1].table.Count > 0 && Random.value < table.slots[1].chance)
						{
							pants = (byte) Random.Range(0, table.slots[1].table.Count);
						}

						byte hat = 255;
						if (table.slots[2].table.Count > 0 && Random.value < table.slots[2].chance)
						{
							hat = (byte) Random.Range(0, table.slots[2].table.Count);
						}

						byte gear = 255;
						if (table.slots[3].table.Count > 0 && Random.value < table.slots[3].chance)
						{
							gear = (byte) Random.Range(0, table.slots[3].table.Count);
						}

						byte move = (byte) Random.Range(0, 4);
						byte idle = (byte) Random.Range(0, 3);

						Vector3 point = spawn.point;
						point += new Vector3(0, 0.5f, 0);

						addZombie(bound, spawnType, (byte) speciality, shirt, pants, hat, gear, move, idle, point, Random.Range(0f, 360f), !LevelNavigation.flagData[bound].spawnZombies || Level.info.type == ELevelType.HORDE);
					}
				}
			}
		}

		private bool canRegionSpawnZombiesFromTable(ZombieRegion region, ZombieTable table)
		{
			if (region.hasBeacon)
			{
				return !table.isMega;
			}
			else
			{
				return !table.isMega || (!region.hasMega && Time.realtimeSinceStartup - region.lastMega > 600);
			}
		}

		public void respawnZombies()
		{
			ZombieRegion region = regions[respawnZombiesBound];

			if (Level.info.type == ELevelType.HORDE)
			{
				if (waveRemaining > 0 || region.alive > 0)
				{
					lastWave = Time.realtimeSinceStartup;
				}

				if (waveRemaining == 0)
				{
					if (region.alive > 0)
					{
						return;
					}

					if (Time.realtimeSinceStartup - lastWave > 10f || waveIndex == 0)
					{
						if (!waveReady)
						{
							_waveReady = true;
							_waveIndex++;
							_waveRemaining = (int) Mathf.Ceil(Mathf.Pow(waveIndex + 5, 1.5f));

							SendWave.InvokeAndLoopback(ENetReliability.Reliable, Provider.GatherRemoteClientConnections(), waveReady, waveIndex);
						}
					}
					else
					{
						if (waveReady)
						{
							_waveReady = false;

							SendWave.InvokeAndLoopback(ENetReliability.Reliable, Provider.GatherRemoteClientConnections(), waveReady, waveIndex);
						}

						return;
					}
				}
			}

			if (!LevelNavigation.flagData[respawnZombiesBound].spawnZombies)
			{
				return;
			}

			if (region.zombies.Count > 0)
			{
				if (!Dedicator.IsDedicatedServer)
				{
					if (!region.hasBeacon && Level.info.type != ELevelType.HORDE)
					{
						return;
					}
				}

				if (region.hasBeacon)
				{
					if (BeaconManager.checkBeacon(respawnZombiesBound).getRemaining() == 0)
					{
						return;
					}
				}

				if (region.respawnZombieIndex >= region.zombies.Count)
				{
					region.respawnZombieIndex = (ushort) (region.zombies.Count - 1);
				}

				Zombie zombie = region.zombies[region.respawnZombieIndex];

				region.respawnZombieIndex++;

				if (region.respawnZombieIndex >= region.zombies.Count)
				{
					region.respawnZombieIndex = 0;
				}

				if (!zombie.isDead)
				{
					return;
				}

				float respawnInterval = Provider.modeConfigData.Zombies.Respawn_Day_Time;
				if (region.hasBeacon)
				{
					respawnInterval = Provider.modeConfigData.Zombies.Respawn_Beacon_Time;
				}
				else if (LightingManager.isFullMoon)
				{
					respawnInterval = Provider.modeConfigData.Zombies.Respawn_Night_Time;
				}

				if (Time.realtimeSinceStartup - zombie.lastDead > respawnInterval)
				{
					ZombieSpawnpoint spawn = LevelZombies.zombies[respawnZombiesBound][Random.Range(0, LevelZombies.zombies[respawnZombiesBound].Count)];

					if (!SafezoneManager.checkPointValid(spawn.point))
					{
						return;
					}

					for (ushort index = 0; index < region.zombies.Count; index++)
					{
						if (!region.zombies[index].isDead && (region.zombies[index].transform.position - spawn.point).sqrMagnitude < 4)
						{
							return;
						}
					}

					byte spawnType = spawn.type;
					ZombieTable table = LevelZombies.tables[spawnType];

					if (canRegionSpawnZombiesFromTable(region, table))
					{
						EZombieSpeciality speciality = EZombieSpeciality.NORMAL;

						if (region.hasBeacon ? BeaconManager.checkBeacon(respawnZombiesBound).getRemaining() == 1 : table.isMega)
						{
							if (!table.isMega)
							{
								for (byte tableIndex = 0; tableIndex < LevelZombies.tables.Count; tableIndex++)
								{
									ZombieTable searchTable = LevelZombies.tables[tableIndex];

									if (searchTable.isMega)
									{
										spawnType = tableIndex;
										table = searchTable;
										break;
									}
								}
							}

							region.lastMega = Time.realtimeSinceStartup;
							region.hasMega = true;

							speciality = EZombieSpeciality.MEGA;
						}
						else if (Level.info.type == ELevelType.SURVIVAL)
						{
							speciality = generateZombieSpeciality(respawnZombiesBound, table);
						}

						int regionMaxBossZombies = LevelNavigation.flagData[respawnZombiesBound].maxBossZombies;
						if (regionMaxBossZombies >= 0 && speciality.IsBoss() && region.aliveBossZombieCount >= regionMaxBossZombies)
						{
							// Reached max boss zombie limit.
							return;
						}

						if (region.hasBeacon)
						{
							BeaconManager.checkBeacon(respawnZombiesBound).spawnRemaining();
						}

						byte shirt;
						byte pants;
						byte hat;
						byte gear;
						table.GetSpawnClothingParameters(out shirt, out pants, out hat, out gear);

						Vector3 point = spawn.point;
						point += new Vector3(0, 0.5f, 0);

						zombie.sendRevive(spawnType, (byte) speciality, shirt, pants, hat, gear, point, Random.Range(0f, 360f));

						if (Level.info.type == ELevelType.HORDE)
						{
							_waveRemaining--;
						}
					}
				}
			}
		}

		// Single-player streaming follows actual nearby zombie *positions*,
		// not solely their original LevelNavigation spawn bound. Otherwise an
		// actor still visible to the player can vanish the instant the player
		// crosses a POI border or the hunt changes briefly to another state.
		// This is intentionally NOT a client network subscription protocol.
		private const float RETAIN_NEARBY_ZOMBIE_DISTANCE_SQR = 48f * 48f;
		private const float RETAIN_ACTIVE_HUNTER_DISTANCE_SQR = 112f * 112f;
		private static bool ShouldRetainZombieRegionForLocalPlayer(int bound)
		{
			if (!Provider.isServer || Dedicator.IsDedicatedServer
				|| regions == null || bound < 0 || bound >= regions.Length
				|| regions[bound] == null || regions[bound].zombies == null)
				return false;
			Player localPlayer = Player.LocalPlayer;
			if (localPlayer == null || localPlayer.life == null
				|| !localPlayer.life.IsAlive)
				return false;

			Vector3 playerPosition = localPlayer.transform.position;
			foreach (Zombie zombie in regions[bound].zombies)
			{
				if (zombie == null || zombie.isDead)
					continue;
				float distanceSqr = (zombie.transform.position - playerPosition).sqrMagnitude;
				// Allow a genuinely active chase farther than the visible nearby
				// bubble, but don't retain a lost/off-map zombie forever.
				if (distanceSqr <= RETAIN_NEARBY_ZOMBIE_DISTANCE_SQR
					|| (zombie.isHunting && distanceSqr <= RETAIN_ACTIVE_HUNTER_DISTANCE_SQR))
					return true;
			}
			return false;
		}

		private static float nextAbandonedPursuitRegionSweep;
		private static void PruneInactivePursuitRegionsServer()
		{
			if (!Provider.isServer || Dedicator.IsDedicatedServer
				|| regions == null || Time.time < nextAbandonedPursuitRegionSweep)
				return;
			nextAbandonedPursuitRegionSweep = Time.time + 3f;
			for (int i = 0; i < regions.Length; i++)
			{
				ZombieRegion region = regions[i];
				if (region == null || !region.isNetworked
					|| region.PlayerCountInRegion > 0
					|| ShouldRetainZombieRegionForLocalPlayer(i))
					continue;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
				Debug.Log("[ZMB-01] Unloading distant inactive zombie home bound " + i);
#endif
				region.destroy();
				region.isNetworked = false;
			}
		}

		private void onBoundUpdated(Player player, byte oldBound, byte newBound)
		{
			if (player.channel.IsLocalPlayer)
			{
				if (LevelNavigation.checkSafe(oldBound) && regions[oldBound].isNetworked)
				{
					// Local-region destruction removes every zombie in the
					// ORIGINAL spawn bound, even if some are physically beside us
					// outside that POI. Keep local visible actors and active hunters;
					// the periodic sweep unloads once all are sufficiently distant.
					if (!Provider.isServer || !ShouldRetainZombieRegionForLocalPlayer(oldBound))
					{
						regions[oldBound].destroy();
						regions[oldBound].isNetworked = false;
					}
#if UNITY_EDITOR || DEVELOPMENT_BUILD
					else
					{
						Debug.Log("[ZMB-01] Retained bound " + oldBound
							+ " after player entered " + newBound);
					}
#endif
				}
			}

			if (Provider.isServer)
			{
				if (LevelNavigation.checkSafe(oldBound))
				{
					if (player.movement.loadedBounds[oldBound].isZombiesLoaded)
					{
						player.movement.loadedBounds[oldBound].isZombiesLoaded = false;
					}

					// Max just to be safe.
					regions[oldBound].PlayerCountInRegion = Mathf.Max(0, regions[oldBound].PlayerCountInRegion - 1);
				}

				if (LevelNavigation.checkSafe(newBound))
				{
					if (!player.movement.loadedBounds[newBound].isZombiesLoaded)
					{
						if (player.channel.IsLocalPlayer)
						{
							// A pursuit may have kept this region alive after the
							// player left it. Its list still contains the ORIGINAL
							// zombies with their immutable bound/id. Regenerating here
							// can reset alive counts or spawn duplicate actors.
							if (!regions[newBound].isNetworked)
							{
								generateZombies(newBound);
								regions[newBound].isNetworked = true;
							}
#if UNITY_EDITOR || DEVELOPMENT_BUILD
							else
							{
								Debug.Log("[ZMB-01] Reused bound " + newBound
									+ " without resetting existing zombie identities");
							}
#endif
						}
						else
						{
							SendZombiesToPlayer(player.channel.owner.transportConnection, newBound);
						}

						player.movement.loadedBounds[newBound].isZombiesLoaded = true;
					}

					regions[newBound].PlayerCountInRegion += 1;
				}
			}
		}

		private void onPlayerCreated(Player player)
		{
			if (Provider.isServer)
			{
				if (player.movement.bound < regions.Length)
				{
					regions[player.movement.bound].PlayerCountInRegion += 1;
				}
			}

			player.movement.onBoundUpdated += onBoundUpdated;
		}

		private void onPlayerDestroyed(Player player)
		{
			if (Provider.isServer)
			{
				if (player.movement.bound < regions.Length)
				{
					// Max just to be safe.
					regions[player.movement.bound].PlayerCountInRegion = Mathf.Max(0, regions[player.movement.bound].PlayerCountInRegion - 1);
				}
			}

			player.movement.onBoundUpdated -= onBoundUpdated;
		}

		private void onLevelLoaded(int level)
		{
			if (level > Level.BUILD_INDEX_MENU)
			{
				seq = 0;

				if (LevelNavigation.bounds == null)
				{
					return;
				}

				_regions = new ZombieRegion[LevelNavigation.bounds.Count];
				regionsWithPlayers = new HashSet<int>();
				for (byte regionIndex = 0; regionIndex < regions.Length; regionIndex++)
				{
					regions[regionIndex] = new ZombieRegion(regionIndex);
					Vector3 center = LevelNavigation.bounds[regionIndex].center;
					regions[regionIndex].isRadioactive = SDG.Framework.Devkit.DeadzoneVolumeManager.Get().IsNavmeshCenterInsideAnyVolume(center);
				}

				cooldowns.Clear();

				wanderingCount = 0;
				tickIndex = 0;
				_tickingZombies = new List<Zombie>();
				AllZombies = new List<Zombie>();

				respawnZombiesBound = 0;
				nextHordeRespawnEventAt = Time.time + HORDE_RESPAWN_EVENT_INTERVAL;
				pendingHordeRespawns = 0;
				pendingHordeBound = -1;
				hordeUsedSpawnpoints.Clear();

				_waveReady = false;
				_waveIndex = 0;
				_waveRemaining = 0;

				onWaveUpdated = null;

				if (Dedicator.IsDedicatedServer)
				{
					if (LevelNavigation.bounds.Count == 0 || LevelZombies.zombies.Length == 0 || LevelNavigation.bounds.Count != LevelZombies.zombies.Length)
					{
						return;
					}

					for (byte bound = 0; bound < LevelNavigation.bounds.Count; bound++)
					{
						generateZombies(bound);
					}
				}
			}

			if (level > Level.BUILD_INDEX_SETUP)
			{
				if (!Dedicator.IsDedicatedServer)
				{
					ZombieClothing.build();
				}
			}
		}

		/// <summary>
		/// Kills night-only zombies at dawn. 
		/// </summary>
		private void onDayNightUpdated(bool isDaytime)
		{
			if (isDaytime == false)
				return;

			foreach (ZombieRegion region in regions)
			{
				foreach (Zombie zombie in region.zombies)
				{
					if (zombie.speciality.IsDLVolatile())
					{
						zombie.killWithFireExplosion();
					}
				}
			}
		}


		private void onPostLevelLoaded(int level)
		{
			if (level > Level.BUILD_INDEX_MENU)
			{
				if (regions == null)
				{
					return;
				}

				for (int index = 0; index < regions.Length; index++)
				{
					regions[index].init();

					if (Provider.isServer)
					{
						InteractableBeacon beacon = BeaconManager.checkBeacon((byte) index);
						if (beacon != null)
						{
							beacon.init(regions[index].alive);
						}

						regions[index].hasBeacon = beacon != null;
					}
				}

				// Delegate is reset during level load.
				LightingManager.onDayNightUpdated += onDayNightUpdated;
			}
		}

		private void onBeaconUpdated(byte nav, bool hasBeacon)
		{
			if (!Provider.isServer)
			{
				return;
			}

			if (regions == null || nav >= regions.Length)
			{
				return;
			}

			if (hasBeacon)
			{
				InteractableBeacon beacon = BeaconManager.checkBeacon(nav);
				beacon.init(regions[nav].alive);
			}

			SendBeacon.InvokeAndLoopback(ENetReliability.Reliable, GatherRemoteClientConnections(nav), nav, hasBeacon);
		}

		private void updateRegionsAndSendZombieStates()
		{
			for (byte regionIndex = 0; regionIndex < regions.Length; ++regionIndex)
			{
				ZombieRegion region = regions[regionIndex];
				region.UpdateRegion();

				if (region.updates > 0)
				{
					if (Dedicator.IsDedicatedServer)
					{
						seq++;
						SendZombieStates.Invoke(ENetReliability.Unreliable, GatherRemoteClientConnections(regionIndex),
							SendZombieStates_Write, regionIndex);

						region.updates = 0;
					}
					else
					{
						foreach (Zombie updated in region.zombies)
						{
							if (updated.isUpdated)
							{
								updated.isUpdated = false;
							}
						}

						region.updates = 0;
					}
				}
			}
		}

		private void SendZombieStates_Write(NetPakWriter writer, byte regionIndex)
		{
			ZombieRegion region = regions[regionIndex];
			writer.WriteUInt8(regionIndex);
			writer.WriteUInt32(seq);
			writer.WriteUInt16(region.updates);
			foreach (Zombie updated in region.zombies)
			{
				if (updated.isUpdated)
				{
					updated.isUpdated = false;
					writer.WriteUInt16(updated.id);
					writer.WriteClampedVector3(updated.transform.position);
					writer.WriteDegrees(updated.transform.eulerAngles.y);
				}
			}
		}

		/// <summary>
		/// Compatibility for earlier custom NPC call sites. Vanilla Unturned
		/// already owns acoustic alerts through AlertTool.alert(position,
		/// radius), which respects authored sound radius, navigation regions,
		/// startle state, and existing pursuit precedence. NEVER dispatch a
		/// second global AllZombies point-alert pass: that replaced native
		/// targets and sent zombies away from genuine gunshots/explosions.
		/// </summary>
		public static void alertZombiesToNoise(Vector3 position, float radius)
		{
			if (!Provider.isServer || !Level.isLoaded
				|| float.IsNaN(radius) || float.IsInfinity(radius) || radius <= 0f
				|| float.IsNaN(position.x) || float.IsInfinity(position.x)
				|| float.IsNaN(position.y) || float.IsInfinity(position.y)
				|| float.IsNaN(position.z) || float.IsInfinity(position.z))
				return;

			AlertTool.alert(position, radius);
		}

		// Ambient migration and horde formation are server-authoritative. They reuse the
		// existing zombie pathfinder and never move a zombie by teleporting it.
		// A horde event revives only dead, preallocated native zombie slots.
		// No extra scene objects, region IDs or network representations.
		private static float nextHordeRespawnEventAt;
		private const float HORDE_RESPAWN_EVENT_INTERVAL = 180f;
		private const int HORDE_RESPAWN_MAX_PER_TICK = 2;
		private static int pendingHordeRespawns;
		private static int pendingHordeBound = -1;
		private static int pendingHordeSpawnCursor;
		private static int pendingHordeZombieCursor;
		private static Vector3 pendingHordeAnchor;
		private const float HORDE_SPAWN_CLUSTER_RADIUS_SQR = 40f * 40f;
		private static readonly HashSet<int> hordeUsedSpawnpoints = new HashSet<int>();
		// Reused preflight workspace. A cluster of individually valid points
		// is not a 20-zombie horde if those points overlap by <3m.
		private static readonly List<Vector3> hordePreflightPositions = new List<Vector3>(30);
		private static float nextAmbientHordeUpdate;
		private const float AMBIENT_HORDE_UPDATE_INTERVAL = 8.0f;
		private const float AMBIENT_HORDE_SEARCH_RADIUS = 32.0f;
		private const float AMBIENT_HORDE_MIN_TRAVEL_DISTANCE = 38.0f;
		private const float AMBIENT_HORDE_MAX_TRAVEL_DISTANCE = 78.0f;
		private const int AMBIENT_HORDE_MIN_SIZE = 10;
		private const int AMBIENT_HORDE_MAX_SIZE = 20;

		private static void UpdateAmbientHordes()
		{
			if (!Provider.isServer || Level.info.type == ELevelType.HORDE || regions == null || regions.Length == 0 || AllZombies == null || AllZombies.Count < AMBIENT_HORDE_MIN_SIZE)
			{
				return;
			}

			if (Time.time < nextAmbientHordeUpdate)
			{
				return;
			}

			nextAmbientHordeUpdate = Time.time + AMBIENT_HORDE_UPDATE_INTERVAL;

			// Randomize the starting point so the same region is not always favored.
			int startIndex = Random.Range(0, AllZombies.Count);
			Zombie leader = null;
			for (int offset = 0; offset < AllZombies.Count; ++offset)
			{
				Zombie candidate = AllZombies[(startIndex + offset) % AllZombies.Count];
				if (candidate == null || candidate.isDead || candidate.isHunting || candidate.isIdleAfterInvestigation || candidate.bound >= regions.Length)
				{
					continue;
				}

				// Do not pull zombies away from a player or from a special encounter.
				if (regions[candidate.bound] == null || regions[candidate.bound].PlayerCountInRegion <= 0)
				{
					continue;
				}

				leader = candidate;
				break;
			}

			if (leader == null)
			{
				return;
			}

			Vector3 destination = leader.transform.position;
			bool foundDestination = false;
			for (int attempt = 0; attempt < 8; ++attempt)
			{
				float angle = Random.value * Mathf.PI * 2.0f;
				float distance = Random.Range(AMBIENT_HORDE_MIN_TRAVEL_DISTANCE, AMBIENT_HORDE_MAX_TRAVEL_DISTANCE);
				Vector3 candidatePoint = leader.transform.position + new Vector3(Mathf.Cos(angle) * distance, 0.0f, Mathf.Sin(angle) * distance);
				if (LevelNavigation.checkNavigation(candidatePoint))
				{
					destination = candidatePoint;
					foundDestination = true;
					break;
				}
			}

			if (!foundDestination)
			{
				return;
			}

			int minimumHordeSize = LightingManager.isFullMoon ? 20 : AMBIENT_HORDE_MIN_SIZE;
			int maximumHordeSize = LightingManager.isFullMoon ? 30 : AMBIENT_HORDE_MAX_SIZE;
			// Use real idle regional population, never synthetic extra spawns.
			int availableMembers = 0;
			float memberRadiusSquared = AMBIENT_HORDE_SEARCH_RADIUS * AMBIENT_HORDE_SEARCH_RADIUS;
			for (int offset = 0; offset < AllZombies.Count; ++offset)
			{
				Zombie candidate = AllZombies[(startIndex + offset) % AllZombies.Count];
				if (candidate != null && !candidate.isDead && !candidate.isHunting
					&& !candidate.isIdleAfterInvestigation && candidate.bound == leader.bound
					&& (candidate.transform.position - leader.transform.position).sqrMagnitude <= memberRadiusSquared)
					++availableMembers;
			}
			if (availableMembers < minimumHordeSize)
				return;

			int alerted = 0;
			int maxHordeSize = Random.Range(minimumHordeSize, maximumHordeSize + 1);
			float groupRadiusSquared = AMBIENT_HORDE_SEARCH_RADIUS * AMBIENT_HORDE_SEARCH_RADIUS;
			// The same destination makes the group converge naturally; pathfinding remains
			// responsible for routing around buildings and terrain.
			for (int offset = 0; offset < AllZombies.Count && alerted < maxHordeSize; ++offset)
			{
				Zombie member = AllZombies[(startIndex + offset) % AllZombies.Count];
				if (member == null || member.isDead || member.isHunting || member.isIdleAfterInvestigation || member.bound != leader.bound)
				{
					continue;
				}

				if ((member.transform.position - leader.transform.position).sqrMagnitude > groupRadiusSquared)
				{
					continue;
				}

				member.alert(destination, false);
				++alerted;
			}
		}

		/// <summary>
		/// Conservative survival spawning (singleplayer or server), and only
		/// through preallocated dead zombie slots with authored spawnpoints.
		/// Never bypass beacon, boss, safezone, regional or network registration.
		/// </summary>
		// Validate that a local authored cluster can actually sustain the
		// requested event size before scheduling any native respawns.
		private static int CountHordeClusterCapacity(int bound, int anchorIndex, int maximum)
		{
			List<ZombieSpawnpoint> points = LevelZombies.zombies[bound];
			ZombieRegion region = regions[bound];
			if (points == null || anchorIndex < 0 || anchorIndex >= points.Count)
				return 0;
			Vector3 center = points[anchorIndex].point;
			hordePreflightPositions.Clear();
			int valid = 0;
			for (int index = 0; index < points.Count; ++index)
			{
				ZombieSpawnpoint spawn = points[index];
				if ((spawn.point - center).sqrMagnitude > HORDE_SPAWN_CLUSTER_RADIUS_SQR
					|| !SafezoneManager.checkPointValid(spawn.point)
					|| !LevelNavigation.checkNavigation(spawn.point)
					|| spawn.type >= LevelZombies.tables.Count
					|| LevelZombies.tables[spawn.type] == null
					|| LevelZombies.tables[spawn.type].isMega)
					continue;
				bool blocked = false;
				if (Provider.clients != null)
					foreach (SteamPlayer client in Provider.clients)
					{
						Player player = client != null ? client.player : null;
						if (player != null && player.life != null && !player.life.isDead
							&& (player.transform.position - spawn.point).sqrMagnitude < 18f * 18f)
						{ blocked = true; break; }
					}
				if (!Dedicator.IsDedicatedServer && Player.LocalPlayer != null
					&& Player.LocalPlayer.life != null && !Player.LocalPlayer.life.isDead
					&& (Player.LocalPlayer.transform.position - spawn.point).sqrMagnitude < 18f * 18f)
					blocked = true;
				if (blocked) continue;
				foreach (Zombie other in region.zombies)
					if (other != null && !other.isDead
						&& (other.transform.position - spawn.point).sqrMagnitude < 9f)
						{ blocked = true; break; }
				if (blocked) continue;
				// Runtime spawn also rejects positions closer than 3 metres
				// to a living zombie. Count the same separation now so the
				// preflight does not promise 30 slots in overlapping points.
				foreach (Vector3 earlier in hordePreflightPositions)
					if ((earlier - spawn.point).sqrMagnitude < 9f)
						{ blocked = true; break; }
				if (blocked) continue;
				hordePreflightPositions.Add(spawn.point);
				if (++valid >= maximum) return valid;
			}
			return valid;
		}

		/// <summary>
		/// false (padrao) = quantidade de zumbis do jogo original: o mapa decide o
		/// maximo por regiao e os zumbis renascem so pelos timers normais.
		/// true = liga os dois extras da Linha 1: eleva cada regiao para 30
		/// (40 na lua cheia) e faz "eventos de horda" que revivem 10-30 zumbis
		/// juntos a cada 180 s.
		/// </summary>
		public static bool UseExtraZombiePopulation = false;

		private static void UpdateHordeRespawnEventServer()
		{
			if (!UseExtraZombiePopulation)
				return;
			if (!Provider.isServer
				|| Level.info.type != ELevelType.SURVIVAL || regions == null
				|| LevelZombies.zombies == null)
				return;
			if (pendingHordeRespawns <= 0)
			{
				if (Time.time < nextHordeRespawnEventAt)
					return;
				nextHordeRespawnEventAt = Time.time + HORDE_RESPAWN_EVENT_INTERVAL;
				pendingHordeBound = -1;
				int required = LightingManager.isFullMoon ? 20 : 10;
				int maximum = LightingManager.isFullMoon ? 30 : 20;
				for (int i = 0; i < regions.Length; ++i)
				{
					ZombieRegion region = regions[i];
					if (region == null || region.PlayerCountInRegion <= 0
						|| region.hasBeacon || !LevelNavigation.flagData[i].spawnZombies
						|| i >= LevelZombies.zombies.Length
						|| LevelZombies.zombies[i] == null)
						continue;
					int dead = 0;
					foreach (Zombie zombie in region.zombies)
						if (zombie != null && zombie.isDead) ++dead;
					if (dead >= required && LevelZombies.zombies[i].Count >= required)
					{
						int chosenAnchor = -1;
						int capacity = 0;
						int pointCount = LevelZombies.zombies[i].Count;
						int startAt = Random.Range(0, pointCount);
						// Limit expensive authored-point scans per event to avoid
						// a hitch when a town contains hundreds of spawnpoints.
						int anchorAttempts = Mathf.Min(pointCount, 12);
						int anchorStride = Mathf.Max(1, pointCount / anchorAttempts);
						for (int candidate = 0; candidate < anchorAttempts; ++candidate)
						{
							int anchorIndex = (startAt + candidate * anchorStride) % pointCount;
							int count = CountHordeClusterCapacity(i, anchorIndex, maximum);
							if (count < required) continue;
							chosenAnchor = anchorIndex;
							capacity = count;
							break;
						}
						if (chosenAnchor < 0) continue;
						pendingHordeBound = i;
						// Preflight the FULL cap, not just the minimum. Otherwise
						// capacity is always 10/20 and the intended variable
						// horde size silently collapses to its minimum.
						pendingHordeRespawns = Random.Range(required,
							Mathf.Min(maximum, Mathf.Min(dead, capacity)) + 1);
						pendingHordeSpawnCursor = chosenAnchor;
						pendingHordeAnchor = LevelZombies.zombies[i][chosenAnchor].point;
						pendingHordeZombieCursor = 0;
						hordeUsedSpawnpoints.Clear();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
						Debug.Log("[ZombieHordeSpawn] Planned size="
							+ pendingHordeRespawns + " region=" + i
							+ " validClusterCapacity=" + capacity
							+ " moon=" + LightingManager.isFullMoon);
#endif
						break;
					}
				}
				if (pendingHordeBound < 0)
					return;
			}
			if (pendingHordeBound < 0 || pendingHordeBound >= regions.Length)
			{
				pendingHordeRespawns = 0;
				return;
			}
			ZombieRegion activeRegion = regions[pendingHordeBound];
			List<ZombieSpawnpoint> points = LevelZombies.zombies[pendingHordeBound];
			if (activeRegion == null || activeRegion.PlayerCountInRegion == 0
				|| activeRegion.hasBeacon || points == null || points.Count == 0
				|| !LevelNavigation.flagData[pendingHordeBound].spawnZombies)
			{
				pendingHordeRespawns = 0;
				return;
			}
			int spawned = 0;
			while (pendingHordeRespawns > 0 && spawned < HORDE_RESPAWN_MAX_PER_TICK
				&& pendingHordeZombieCursor < activeRegion.zombies.Count)
			{
				Zombie zombie = activeRegion.zombies[pendingHordeZombieCursor++];
				if (zombie == null || !zombie.isDead) continue;
				bool valid = false;
				for (int check = 0; check < points.Count; ++check)
				{
					int index = (pendingHordeSpawnCursor + check) % points.Count;
					if (hordeUsedSpawnpoints.Contains(index)) continue;
					ZombieSpawnpoint spawn = points[index];
					// Keep all revived members in one actual local group, not
					// scattered over the entire navigation region.
					if ((spawn.point - pendingHordeAnchor).sqrMagnitude > HORDE_SPAWN_CLUSTER_RADIUS_SQR)
						continue;
					if (!SafezoneManager.checkPointValid(spawn.point)
						|| !LevelNavigation.checkNavigation(spawn.point)) continue;
					// Do not materialize a fresh horde immediately beside a
					// connected player; native visibility, collision and spawning
					// should have time to resolve naturally.
					bool nearPlayer = false;
					if (Provider.clients != null)
					{
						foreach (SteamPlayer client in Provider.clients)
						{
							Player player = client != null ? client.player : null;
							if (player != null && player.life != null && !player.life.isDead
								&& (player.transform.position - spawn.point).sqrMagnitude < 18f * 18f)
							{ nearPlayer = true; break; }
						}
					}
					if (!Dedicator.IsDedicatedServer && Player.LocalPlayer != null
						&& Player.LocalPlayer.life != null && !Player.LocalPlayer.life.isDead
						&& (Player.LocalPlayer.transform.position - spawn.point).sqrMagnitude < 18f * 18f)
						nearPlayer = true;
					if (nearPlayer) continue;
					bool occupied = false;
					foreach (Zombie other in activeRegion.zombies)
						if (other != null && !other.isDead
							&& (other.transform.position - spawn.point).sqrMagnitude < 9f)
						{ occupied = true; break; }
					if (occupied) continue;
					// Map assets/authoring can differ after the cluster
					// preflight. Never index an invalid table during a batch.
					if (spawn.type >= LevelZombies.tables.Count) continue;
					ZombieTable table = LevelZombies.tables[spawn.type];
					if (table == null || table.isMega) continue;
					byte shirt, pants, hat, gear;
					table.GetSpawnClothingParameters(out shirt, out pants, out hat, out gear);
					EZombieSpeciality kind = generateZombieSpeciality((byte)pendingHordeBound, table);
					if (kind.IsBoss()) kind = EZombieSpeciality.NORMAL;
					zombie.sendRevive(spawn.type, (byte)kind, shirt, pants, hat, gear,
						spawn.point + Vector3.up * 0.5f, Random.Range(0f, 360f));
					hordeUsedSpawnpoints.Add(index);
					pendingHordeSpawnCursor = (index + 1) % points.Count;
					pendingHordeRespawns--;
					spawned++;
					valid = true;
					break;
				}
				if (!valid) { pendingHordeRespawns = 0; break; }
			}
			if (pendingHordeZombieCursor >= activeRegion.zombies.Count)
				pendingHordeRespawns = 0;
		}

		private void Update()
		{
			if (!Level.isLoaded)
			{
				return;
			}

			// A region held alive for a real chase is released only after
			// it has no local player AND no still-hunting zombie.
			PruneInactivePursuitRegionsServer();

			if (!Provider.isServer && AllZombies != null)
			{
				foreach (Zombie zombie in AllZombies)
				{
					try
					{
						// We *shouldn't* have null zombies but we don't want to take risks when this hack is right before a major update.
						zombie?.OnUpdate();
					}
					catch (System.Exception exception)
					{
						UnturnedLog.exception(exception, $"Caught exception updating zombie:");
					}
				}

				return;
			}

			if (LevelNavigation.bounds == null || LevelNavigation.bounds.Count == 0 || LevelZombies.zombies == null || LevelZombies.zombies.Length == 0 || LevelNavigation.bounds.Count != LevelZombies.zombies.Length)
			{
				return;
			}

			if (regions == null || tickingZombies == null)
			{
				return;
			}

			// Mobile NPCs are not Provider.clients, so vanilla player alerting cannot wake
			// nearby zombies for them. Periodically test all zombies for nearby visible NPCs.
			if (Provider.isServer && AllZombies != null && Time.time >= nextMobileNPCTargetScan)
			{
				nextMobileNPCTargetScan = Time.time + MOBILE_NPC_TARGET_SCAN_INTERVAL;
				if (MobileNPCRegistry.CountLivingDrivers() > 0)
				{
					for (int i = 0; i < AllZombies.Count; ++i)
					{
						Zombie zombie = AllZombies[i];
						zombie?.TryAcquireVisibleMobileNPCTarget();
					}
				}
			}

			// Ambient horde formation is explicitly triggered below by a
			// conservative, population-limited region event rather than each
			// zombie independently receiving imaginary noise.

			int start;
			int end;

			if (Dedicator.IsDedicatedServer)
			{
				if (tickIndex >= tickingZombies.Count)
				{
					tickIndex = 0;
				}

				start = tickIndex;
				end = start + 50;
				if (end >= tickingZombies.Count)
				{
					end = tickingZombies.Count;
				}

				tickIndex = end;
			}
			else
			{
				start = 0;
				end = tickingZombies.Count;
			}

			UnityEngine.Profiling.Profiler.BeginSample("TickZombies");
			for (int index = end - 1; index >= start; index--)
			{
				Zombie zombie = tickingZombies[index];

				if (zombie == null)
				{
					// Self-heal stale entries left by destroyed or externally removed zombies.
					// Iterate backwards, so removing the current entry does not skip earlier entries.
					tickingZombies.RemoveAt(index);
					if (!hasWarnedMissingTickZombie)
					{
						hasWarnedMissingTickZombie = true;
						UnturnedLog.warn("Removed a missing zombie reference from tickingZombies. Further occurrences will be suppressed.");
					}
					continue;
				}

				zombie.tick();

				// A zombie can keep hunting across navigation / POI boundaries
				// even after the player leaves the region where it originally spawned.
				// The historical optimization below updates only regions containing
				// players, so a cross-region pursuer would otherwise stop publishing
				// movement / stuck detection while still receiving hunt ticks.
				//
				// Process this *already budgeted* active hunter here rather than
				// iterating every zombie in empty regions. Zombies whose origin
				// region has players are updated by the normal regional pass below,
				// so none gets duplicate OnUpdate calls.
				if (zombie.isHunting && !zombie.isDead && regions != null
					&& zombie.bound < regions.Length)
				{
					ZombieRegion homeRegion = regions[zombie.bound];
					if (homeRegion != null && homeRegion.PlayerCountInRegion < 1)
						zombie.OnUpdate();
				}
			}
			UnityEngine.Profiling.Profiler.EndSample();

			UnityEngine.Profiling.Profiler.BeginSample("TickZombiesInRegionsWithPlayers");
			foreach (int updateRegionIndex in regionsWithPlayers)
			{
				ZombieRegion region = regions[updateRegionIndex];
				foreach (Zombie zombie in region.zombies)
				{
					try
					{
						// We *shouldn't* have null zombies but we don't want to take risks when this hack is right before a major update.
						zombie?.OnUpdate();
					}
					catch (System.Exception exception)
					{
						UnturnedLog.exception(exception, $"Caught exception updating zombie:");
					}
				}
			}
			UnityEngine.Profiling.Profiler.EndSample();

			// Non-hunting actors from a retained (now unoccupied) home bound
			// still need their normal snapshot/idle audio updates while physically
			// near the local player. Active hunters and occupied home regions
			// have already been handled above; never duplicate their OnUpdate.
			if (Provider.isServer && !Dedicator.IsDedicatedServer
				&& Player.LocalPlayer != null && regions != null)
			{
				Vector3 localPosition = Player.LocalPlayer.transform.position;
				for (int regionIndex = 0; regionIndex < regions.Length; ++regionIndex)
				{
					ZombieRegion retained = regions[regionIndex];
					if (retained == null || !retained.isNetworked
						|| retained.PlayerCountInRegion > 0)
						continue;
					foreach (Zombie zombie in retained.zombies)
					{
						if (zombie != null && !zombie.isDead && !zombie.isHunting
							&& (zombie.transform.position - localPosition).sqrMagnitude
								<= RETAIN_NEARBY_ZOMBIE_DISTANCE_SQR)
							zombie.OnUpdate();
					}
				}
			}

			if (Time.realtimeSinceStartup - lastTick > Provider.UPDATE_TIME)
			{
				lastTick += Provider.UPDATE_TIME;
				if (Time.realtimeSinceStartup - lastTick > Provider.UPDATE_TIME)
				{
					lastTick = Time.realtimeSinceStartup;
				}

				UnityEngine.Profiling.Profiler.BeginSample("ZombieManager.updateRegionsAndSendZombieStates()");
				updateRegionsAndSendZombieStates();
				UnityEngine.Profiling.Profiler.EndSample();
			}

			UnityEngine.Profiling.Profiler.BeginSample("ZombieManager.respawnZombies()");
			respawnZombies();
			UnityEngine.Profiling.Profiler.EndSample();

			UpdateHordeRespawnEventServer();

			respawnZombiesBound++;

			if (respawnZombiesBound >= LevelZombies.zombies.Length)
			{
				respawnZombiesBound = 0;
			}
		}

		private void Start()
		{
			manager = this;
			CommandLogMemoryUsage.OnExecuted += OnLogMemoryUsage;

			Level.onLevelLoaded += onLevelLoaded;
			Level.onPostLevelLoaded += onPostLevelLoaded;
			Player.onPlayerCreated += onPlayerCreated;
			Player.onPlayerDestroyed += onPlayerDestroyed;
			BeaconManager.onBeaconUpdated += onBeaconUpdated;

			if (!Dedicator.IsDedicatedServer)
			{
				Assets.onAssetsRefreshed += OnAssetsRefreshed;
			}
		}

		private void OnAssetsRefreshed()
		{
			Assets.onAssetsRefreshed -= OnAssetsRefreshed;

			MasterBundleConfig core = Assets.findMasterBundleByName("core.masterbundle");
			if (core == null)
			{
				UnturnedLog.warn("Unable to load default zombie sounds");
				return;
			}

			roars = new AudioClip[16];
			for (int index = 0; index < roars.Length; index++)
			{
				roars[index] = core.assetBundle.LoadAsset<AudioClip>($"Assets/CoreMasterBundle/Sounds/Zombies/Roars/Roar_{index}.mp3");
			}

			groans = new AudioClip[5];
			for (int index = 0; index < groans.Length; index++)
			{
				groans[index] = core.assetBundle.LoadAsset<AudioClip>($"Assets/CoreMasterBundle/Sounds/Zombies/Groans/Groan_{index}.mp3");
			}

			spits = new AudioClip[4];
			for (int index = 0; index < spits.Length; index++)
			{
				spits[index] = core.assetBundle.LoadAsset<AudioClip>($"Assets/CoreMasterBundle/Sounds/Zombies/Spits/Spit_{index}.mp3");
			}

			dl_attacks = new AudioClip[6];
			for (int index = 0; index < dl_attacks.Length; index++)
			{
				dl_attacks[index] = core.assetBundle.LoadAsset<AudioClip>($"Assets/CoreMasterBundle/Sounds/Zombies/DL_Volatile/volatile00_attack_0{index}.wav");
			}

			dl_deaths = new AudioClip[4];
			for (int index = 0; index < dl_deaths.Length; index++)
			{
				dl_deaths[index] = core.assetBundle.LoadAsset<AudioClip>($"Assets/CoreMasterBundle/Sounds/Zombies/DL_Volatile/volatile00_death_0{index}.wav");
			}

			dl_enemy_spotted = new AudioClip[4];
			for (int index = 0; index < dl_enemy_spotted.Length; index++)
			{
				dl_enemy_spotted[index] = core.assetBundle.LoadAsset<AudioClip>($"Assets/CoreMasterBundle/Sounds/Zombies/DL_Volatile/volatile00_enemy_spotted_0{index}.wav");
			}

			dl_taunt = new AudioClip[4];
			for (int index = 0; index < dl_taunt.Length; index++)
			{
				dl_taunt[index] = core.assetBundle.LoadAsset<AudioClip>($"Assets/CoreMasterBundle/Sounds/Zombies/DL_Volatile/volatile_taunt_0{index}.wav");
			}
		}

		private void OnLogMemoryUsage(List<string> results)
		{
			results.Add($"Zombie regions: {regions.Length}");
			int zombies = 0;
			int aliveZombies = 0;
			int aliveBossZombies = 0;
			foreach (ZombieRegion region in regions)
			{
				zombies += region.zombies?.Count ?? 0;
				aliveZombies += region.alive;
				aliveBossZombies += region.aliveBossZombieCount;
			}
			if (zombies != AllZombies.Count)
			{
				UnturnedLog.error($"AllZombies doesn't match per-region count! (AllZombies: {AllZombies.Count}, Total: {zombies})");
			}
			results.Add($"Zombies: {zombies}");
			results.Add($"Alive zombies: {aliveZombies}");
			results.Add($"Alive boss zombies: {aliveBossZombies}");

			results.Add($"Ticking zombies: {tickingZombies.Count}");
		}

		public static PooledTransportConnectionList GatherClientConnections(byte bound)
		{
			PooledTransportConnectionList list = TransportConnectionListPool.Get();
			foreach (SteamPlayer client in Provider.clients)
			{
				if (client.player != null && client.player.movement.bound == bound)
				{
					list.Add(client.transportConnection);
				}
			}
			return list;
		}

		[System.Obsolete("Replaced by GatherClientConnections")]
		public static IEnumerable<ITransportConnection> EnumerateClients(byte bound)
		{
			return GatherClientConnections(bound);
		}

		public static PooledTransportConnectionList GatherRemoteClientConnections(byte bound)
		{
			PooledTransportConnectionList list = TransportConnectionListPool.Get();
			foreach (SteamPlayer client in Provider.clients)
			{
#if !DEDICATED_SERVER
				if (client.IsLocalServerHost)
					continue;
#endif // !DEDICATED_SERVER

				if (client.player != null && client.player.movement.bound == bound)
				{
					list.Add(client.transportConnection);
				}
			}
			return list;
		}

		[System.Obsolete("Replaced by GatherRemoteClientConnections")]
		public static IEnumerable<ITransportConnection> EnumerateClients_Remote(byte bound)
		{
			return GatherRemoteClientConnections(bound);
		}
	}
}
