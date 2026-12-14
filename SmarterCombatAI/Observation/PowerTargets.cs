using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using SmarterCombatAI.Observation.Families;
using Verse;

namespace SmarterCombatAI.Observation
{
    internal enum PowerRole
    {
        None,
        Producer,
        Battery,
        Transmitter,
    }

    /// <summary>Reads sabotage targets from the power network the game actually uses.</summary>
    internal sealed class PowerTargets
    {
        private static readonly AccessTools.FieldRef<CompProperties_Power, float> BasePowerConsumption =
            AccessTools.FieldRefAccess<CompProperties_Power, float>("basePowerConsumption");

        private readonly Dictionary<PowerNet, int> defensesByNet = new Dictionary<PowerNet, int>();

        public void Clear() => defensesByNet.Clear();

        public static bool IsUntargetableInfrastructure(Building building) =>
            !IsExposed(building.def) && RoleOf(building.GetComp<CompPower>()) != PowerRole.None;

        internal static bool IsExposed(ThingDef def) =>
            def.selectable && def.useHitPoints && def.destroyable
            && def.building != null && def.building.isTargetable
            && def.building.canBeDamagedByAttacks && !def.building.ai_neverTrashThis;

        internal static PowerRole RoleOf(CompPower comp) => comp switch
        {
            CompPowerBattery => PowerRole.Battery,
            CompPowerTransmitter => PowerRole.Transmitter,
            CompPowerPlant => PowerRole.Producer,
            CompPower source when BasePowerConsumption(source.Props) < 0f => PowerRole.Producer,
            CompPower transmitter when transmitter.GetType() != typeof(CompPowerTrader)
                && transmitter.Props.transmitsPower && BasePowerConsumption(transmitter.Props) == 0f
                => PowerRole.Transmitter,
            _ => PowerRole.None,
        };

        public void Read(DecisionContext context, ref StructureInfo structure)
        {
            if (!(structure.Thing is Building building) || structure.Relation != StructureRelation.Hostile || !IsExposed(building.def))
            {
                return;
            }

            CompPower comp = building.GetComp<CompPower>();
            PowerRole role = RoleOf(comp);
            ReadPreResolved(context, comp, role, ref structure);
        }

        internal void ReadPreResolved(DecisionContext context, CompPower comp, PowerRole role, ref StructureInfo structure)
        {
            PowerNet net = comp?.PowerNet;
            if (role == PowerRole.None || net == null)
            {
                return;
            }

            if (!defensesByNet.TryGetValue(net, out int defenses))
            {
                foreach (CompPowerTrader consumer in net.powerComps)
                {
                    if (consumer.PowerOn && BasePowerConsumption(consumer.Props) > 0f
                        && consumer.parent is Building_TurretGun turret && turret.AttackVerb != null
                        && StructureFamily.TurretCanFire(turret)
                        && Targets.RelationOf(context, turret) == StructureRelation.Hostile)
                    {
                        defenses++;
                    }
                }

                defensesByNet.Add(net, defenses);
            }

            if (defenses > 0)
            {
                structure.PowerRole = role;
                structure.PoweredDefenses = defenses;
                structure.PowerOrExplosive = true;
            }
        }
    }
}
