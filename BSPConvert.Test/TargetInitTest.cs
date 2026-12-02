using BSPConvert.Lib;
using LibBSP;
using System.Text;

namespace BSPConvert.Test
{
	public class TargetInitTest
	{
		private const string MachineGun = "weapon_momentum_df_machinegun";

		private const string PlasmaGun = "weapon_momentum_df_plasmagun";
		private const string RocketLauncher = "weapon_momentum_df_rocketlauncher";

		private static Entity ConvertTriggerWithTargetInit(int spawnflags, string extraEntities = "")
		{
			var text = "{\n\"classname\" \"worldspawn\"\n}\n" +
				"{\n\"model\" \"*1\"\n\"target\" \"init\"\n\"classname\" \"trigger_multiple\"\n}\n" +
				$"{{\n\"targetname\" \"init\"\n\"spawnflags\" \"{spawnflags}\"\n\"classname\" \"target_init\"\n}}\n" +
				extraEntities;
			var q3Entities = new Entities(Encoding.ASCII.GetBytes(text));
			var converter = new EntityConverter(null!, q3Entities, new Entities(), "sky", 50, false, "vq3", null!, new DebugLogger());
			converter.Convert();
			return q3Entities.First(e => e.ClassName == "trigger_multiple");
		}

		private static string TargetGive(string weaponClass, string name) =>
			$"{{\n\"targetname\" \"init\"\n\"target\" \"{name}\"\n\"classname\" \"target_give\"\n}}\n" +
			$"{{\n\"targetname\" \"{name}\"\n\"count\" \"200\"\n\"classname\" \"{weaponClass}\"\n}}\n";

		private static bool Fires(Entity trigger, string action, string param) =>
			trigger.connections.Any(c => c.name == "OnTrigger" && c.target == "!player" && c.action == action && c.param == param);

		// The engine fires outputs last to first
		private static List<string> GivenWeapons(Entity trigger) =>
			trigger.connections.Where(c => c.action == "GiveWeapon").Select(c => c.param).Reverse().ToList();

		[Test]
		public void ResetGivesMachineGunBack()
		{
			var trigger = ConvertTriggerWithTargetInit(3); // KEEPARMOR | KEEPHEALTH
			Assert.That(Fires(trigger, "RemoveWeapon", "weapon_momentum_df_rocketlauncher"));
			Assert.That(Fires(trigger, "GiveWeapon", MachineGun));
			Assert.That(Fires(trigger, "SetBullets", "-1"));
			Assert.That(Fires(trigger, "RemoveWeapon", MachineGun), Is.False);
		}

		[Test]
		public void RemoveMachineGunRemovesIt()
		{
			var trigger = ConvertTriggerWithTargetInit(57); // KEEPARMOR | KEEPPOWERUPS | KEEPHOLDABLE | REMOVEMACHINEGUN
			Assert.That(Fires(trigger, "RemoveWeapon", MachineGun));
			Assert.That(Fires(trigger, "SetBullets", "0"));
			Assert.That(Fires(trigger, "GiveWeapon", MachineGun), Is.False);
		}

		[Test]
		public void KeepWeaponsIgnoresRemoveMachineGun()
		{
			var trigger = ConvertTriggerWithTargetInit(4 | 32); // KEEPWEAPONS | REMOVEMACHINEGUN
			Assert.That(trigger.connections.Any(c => c.action is "RemoveWeapon" or "GiveWeapon" or "SetBullets"), Is.False);
		}

		[Test]
		public void GivenWeaponIsSwitchedToAfterTheReset()
		{
			var trigger = ConvertTriggerWithTargetInit(8, TargetGive("weapon_plasmagun", "pg")); // KEEPPOWERUPS
			Assert.That(GivenWeapons(trigger), Is.EqualTo(new[] { MachineGun, PlasmaGun }));

			var cells = trigger.connections.Where(c => c.action == "SetCells").Select(c => c.param).Reverse();
			Assert.That(cells, Is.EqualTo(new[] { "0", "200" }));
			Assert.That(Fires(trigger, "RemoveWeapon", PlasmaGun), Is.False);
		}

		[Test]
		public void WeaponsAreGivenInQuake3Order()
		{
			var trigger = ConvertTriggerWithTargetInit(4, TargetGive("weapon_rocketlauncher", "rl") + TargetGive("weapon_plasmagun", "pg")); // KEEPWEAPONS
			Assert.That(GivenWeapons(trigger), Is.EqualTo(new[] { RocketLauncher, PlasmaGun }));
		}
	}
}
