using System;
using System.Collections.Generic;
using UnityEngine;
using VikingLib.Combat;
using VikingLib.Stats;
using VikingLib.UI;
using RestedRites.Configuration;
using RestedRites.Patches;
using RestedRites.Rites;

namespace RestedRites.Services
{
    public static class RestedRitesStatAdapter
    {
        public const string OwnerKey = "RestedRites";

        private static bool _initialized = false;
        private static bool s_bloodboundEmpowered = false;

        public static void Init()
        {
            if (_initialized) return;
            _initialized = true;

            // 1. Pipeline Phase 1: Attacker Modifiers
            DamagePipeline.RegisterHandler(DamagePhase.AttackerModifiers, 50, OnAttackerModifiers);

            // 2. Pipeline Defensive Hook: Carapace Ward & Slime Splash
            DamagePipeline.OnHitTaken += OnHitTaken;

            // 3. Pipeline Lethal Hit: Vile Last Stand Death Defiance
            DamagePipeline.OnLethalHit += OnLethalHit;

            // 4. Pipeline OnKill: Bloodbound 3pc Empower
            DamagePipeline.OnKill += OnKill;

            // 5. Pipeline OnCriticalHit: Brenna Fireball Blast
            DamagePipeline.OnCriticalHit += OnCriticalHit;

            // 6. Pipeline Phase 6: PostHitProcs (Fenring, Tar, Chill)
            DamagePipeline.RegisterHandler(DamagePhase.PostHitProcs, 50, OnPostHitProcs);

            // 7. Compendium: Register custom 'Rested Rites' category in Hugin's Compendium
            CharacterStatsGlossaryPanel.RegisterCustomCategory("Rested Rites", ProvideGlossaryCategory, priority: 50);
        }

        public static void SyncPlayer(Player? player)
        {
            if (player == null || player != Player.m_localPlayer || !ModConfig.ModEnabled.Value)
            {
                if (player != null)
                {
                    CharacterStatManager.RemoveModifiersByOwner(player, OwnerKey);
                }
                return;
            }

            var seMan = player.GetSEMan();
            if (seMan == null)
            {
                CharacterStatManager.RemoveModifiersByOwner(player, OwnerKey);
                return;
            }

            var rested = seMan.GetStatusEffect(StringExtensionMethods.GetStableHashCode("Rested")) as SE_Rested;
            if (rested == null)
            {
                CharacterStatManager.RemoveModifiersByOwner(player, OwnerKey);
                return;
            }

            int comfort = SERestedPatch.GetComfortLevel(rested);
            var activeEntries = AttunementManager.GetActiveEntries(player, comfort);
            var modifiers = new List<StatModifier>(64);

            // 1. Evaluate Active Trophy Rites
            for (int i = 0; i < activeEntries.Count; i++)
            {
                var entry = activeEntries[i];
                if (RiteDatabase.TryGetRite(entry.PrefabName, out var rite))
                {
                    foreach (var mod in rite.CreateModifiers(player, comfort, i, OwnerKey))
                    {
                        modifiers.Add(mod);
                    }
                }
            }

            // 2. Evaluate Active Set Bonuses
            var activeSetCounts = AttunementManager.GetActiveSetCounts(player);
            foreach (var kvp in activeSetCounts)
            {
                if (SetDatabase.TryGetSet(kvp.Key, out var set))
                {
                    foreach (var mod in set.CreateModifiers(player, kvp.Value, OwnerKey))
                    {
                        modifiers.Add(mod);
                    }
                }
            }

            // 3. Atomically Replace All RestedRites Modifiers
            CharacterStatManager.ReplaceModifiersByOwner(player, OwnerKey, modifiers);
        }

        private static void OnAttackerModifiers(DamageContext ctx)
        {
            if (ctx.Attacker is not Player player || player != Player.m_localPlayer) return;

            // The Bloodbound 3-Piece: Empowered Damage on Next Attack after Kill
            if (s_bloodboundEmpowered && AttunementManager.HasActiveSetBonus(player, SetId.TheBloodbound, 3))
            {
                s_bloodboundEmpowered = false;
                ctx.AddMultiplier(ModConfig.Set_Bloodbound_3pc_DamageMultiplier.Value, "The Bloodbound (Empowered)");
                FeedbackManager.TriggerBloodboundStrike(ctx.Hit.m_point);
            }

            // The Plains Tribe 4-Piece: Fire damage from Physical (using first-class VikingLib API)
            if (AttunementManager.HasActiveSetBonus(player, SetId.ThePlainsTribe, 4))
            {
                ctx.AddExtraDamageFromPhysical(DamageType.Fire, ModConfig.Set_PlainsTribe_4pc_FireDamagePercent.Value * 0.01f, "The Plains Tribe (4pc)");
            }

            // The Charred Duo 2-Piece: Damage with Elemental Arrows
            if (ctx.Hit.m_ranged && AttunementManager.HasActiveSetBonus(player, SetId.TheCharredDuo, 2))
            {
                if (ctx.GetTotalElementalDamage() > 0.01f || ctx.GetDamage(DamageType.Poison) > 0.01f || ctx.GetDamage(DamageType.Spirit) > 0.01f)
                {
                    ctx.AddIncreasedPercent(ModConfig.Set_CharredDuo_2pc_ElementalArrowDamage.Value * 0.01f, "The Charred Duo");
                }
            }
        }

        private static void OnHitTaken(DamageContext ctx)
        {
            if (ctx.Target is not Player player || player != Player.m_localPlayer) return;

            // Seeker Soldier (Carapace Ward): Damage Reduction on First Hit (managed via ProcCooldownManager)
            if (AttunementManager.TryGetActivePower(player, TrophyId.SeekerSoldier, out float wardPower))
            {
                float baseCd = ModConfig.SeekerSoldier_CooldownSeconds.Value;
                float cd = wardPower > 0.01f ? (baseCd / wardPower) : baseCd;
                if (ProcCooldownManager.TryTrigger(player, "RestedRites_CarapaceWard", cd, persist: false))
                {
                    float rawIncoming = ctx.GetTotalDamage();

                    // Apply physical mitigation
                    float mitPercent = ModConfig.SeekerSoldier_DamageMitigation.Value;
                    float mitMult = Mathf.Clamp01(1f - mitPercent * 0.01f);
                    ctx.AddMultiplier(mitMult, "Carapace Ward", DamageType.Blunt);
                    ctx.AddMultiplier(mitMult, "Carapace Ward", DamageType.Slash);
                    ctx.AddMultiplier(mitMult, "Carapace Ward", DamageType.Pierce);
                    FeedbackManager.TriggerCarapaceWard(player, ctx.Hit.m_point);
                    player.Message(MessageHud.MessageType.TopLeft, $"Carapace Ward absorbed {mitPercent:0}% damage! ({cd:F0}s CD)");

                    // The Hive Chitin 3-Piece: Carapace Counter (Reflect damage back via DamagePipeline.ReflectDamage)
                    if (ctx.Attacker != null && AttunementManager.HasActiveSetBonus(player, SetId.TheHiveChitin, 3))
                    {
                        float reflectFrac = ModConfig.Set_HiveChitin_3pc_ReflectPercent.Value * 0.01f;
                        if (DamagePipeline.ReflectDamage(player, ctx.Attacker, ctx, reflectFrac, DamageType.Blunt, "Carapace Counter"))
                        {
                            FeedbackManager.TriggerCarapaceCounter(ctx.Attacker, rawIncoming * reflectFrac);
                            player.Message(MessageHud.MessageType.TopLeft, $"<color=#00FFFF><b>Carapace Counter: Reflected {ModConfig.Set_HiveChitin_3pc_ReflectPercent.Value:0}% damage!</b></color>");
                        }
                    }
                }
            }

            // The Gelatinous Horde 3-Piece: Slime Splash (Chills Melee Attackers via ApplyOnHitStatus)
            if (ctx.Attacker != null && !ctx.Hit.m_ranged && AttunementManager.HasActiveSetBonus(player, SetId.TheGelatinousHorde, 3))
            {
                DamagePipeline.ApplyOnHitStatus(ctx.Attacker, "Frost", 0f, ModConfig.Set_GelatinousHorde_3pc_ChillDuration.Value, player);
            }
        }

        private static void OnLethalHit(DamageContext ctx)
        {
            if (ctx.Target is not Player player || player != Player.m_localPlayer) return;

            // Vile (Last Stand): Survive lethal damage & heal (persisted across relogs via ProcCooldownManager)
            if (AttunementManager.TryGetActivePower(player, TrophyId.Vile, out float vileBonus))
            {
                float cd = AttunementManager.HasActiveSetBonus(player, SetId.TheDraugrRevenants, 3)
                    ? ModConfig.Set_DraugrRevenants_3pc_LastStandCooldownSeconds.Value
                    : ModConfig.Vile_CooldownSeconds.Value;
                if (ProcCooldownManager.TryTrigger(player, "RestedRites_LastStand", cd, persist: true))
                {
                    // Clamps lethal blow to 1 HP
                    ctx.DefyDeath();

                    float healAmount = player.GetMaxHealth() * (vileBonus / 100f);
                    player.Heal(healAmount, true);
                    FeedbackManager.TriggerLastStand(player, healAmount);

                    if (AttunementManager.HasActiveSetBonus(player, SetId.TheDraugrRevenants, 3))
                    {
                        player.AddStamina(player.GetMaxStamina());
                        player.Message(MessageHud.MessageType.Center, "<color=#00FFFF><b>Last Stand: Defied Death & Restored Stamina!</b></color>");
                    }
                    else
                    {
                        player.Message(MessageHud.MessageType.Center, "<color=#FFD700><b>Last Stand: Defied Death!</b></color>");
                    }
                }
            }
        }

        private static void OnKill(Character attacker, Character victim, DamageContext ctx)
        {
            if (attacker is not Player player || player != Player.m_localPlayer) return;

            // The Bloodbound 3-Piece: Empower Next Attack
            if (AttunementManager.HasActiveSetBonus(player, SetId.TheBloodbound, 3))
            {
                s_bloodboundEmpowered = true;
                player.Message(MessageHud.MessageType.TopLeft, $"<color=#FF4500><b>Bloodbound: Next attack deals {ModConfig.Set_Bloodbound_3pc_DamageMultiplier.Value:0.#}x damage!</b></color>");
            }
        }

        private static void OnCriticalHit(Character attacker, Character victim, DamageContext ctx)
        {
            if (attacker is not Player player || player != Player.m_localPlayer) return;

            // Brenna (Brenna's Pyre): Crits & Sneak Hits trigger an AoE Fireball Blast
            if (AttunementManager.TryGetActivePower(player, TrophyId.Brenna, out float brennaPower))
            {
                float totalDamage = ctx.GetTotalDamage();
                float aoeFire = totalDamage * (brennaPower / 100f);
                Vector3 burstPoint = ctx.Hit.m_point != Vector3.zero
                    ? ctx.Hit.m_point
                    : (victim != null ? victim.GetCenterPoint() : player.transform.position);

                FeedbackManager.TriggerBrennaFireburst(burstPoint, aoeFire, player);
            }
        }

        private static void OnPostHitProcs(DamageContext ctx)
        {
            if (ctx.Attacker is not Player attacker || attacker != Player.m_localPlayer) return;

            var target = ctx.Target;

            // Fenring (Predator's Rush): +Speed on Hit
            if (AttunementManager.TryGetActivePower(attacker, TrophyId.Fenring, out _))
            {
                FeedbackManager.TriggerSpeedBoost(attacker);
            }

            // Growth (Tar Coating): Heavy/ranged or light proc chance via ApplyOnHitStatus
            if (target != null && AttunementManager.TryGetActivePower(attacker, TrophyId.Growth, out float tarPower))
            {
                bool isRanged = ctx.Hit.m_ranged;
                float chance = isRanged ? tarPower : ModConfig.Growth_TarProcChanceLight.Value;
                if (UnityEngine.Random.Range(0f, 100f) < chance)
                {
                    DamagePipeline.ApplyOnHitStatus(target, "Tarred", 0f, ModConfig.Growth_TarDuration.Value, attacker);
                    FeedbackManager.TriggerTarProc(target);
                }
            }

            // Frost Blob (Numbing Touch): Heavy/ranged or light proc chance via ApplyOnHitStatus
            if (target != null && AttunementManager.TryGetActivePower(attacker, TrophyId.FrostBlob, out float frostPower))
            {
                bool isRanged = ctx.Hit.m_ranged;
                float chance = isRanged ? frostPower : ModConfig.FrostBlob_ChillProcChanceLight.Value;
                if (UnityEngine.Random.Range(0f, 100f) < chance)
                {
                    DamagePipeline.ApplyOnHitStatus(target, "Frost", 0f, ModConfig.FrostBlob_ChillDuration.Value, attacker);
                    FeedbackManager.TriggerFrostProc(target);
                }
            }
        }

        /// <summary>
        /// Provides structured rows for the 'Rested Rites' category inside Hugin's Compendium (Character Stats panel).
        /// Automatically sparse-pruned by VikingLib when empty.
        /// </summary>
        private static IEnumerable<(string Label, string FormattedValue)>? ProvideGlossaryCategory(Player player)
        {
            if (player == null || !ModConfig.ModEnabled.Value) return null;

            var attunedEntries = AttunementManager.GetAttunedEntries(player);
            if (attunedEntries.Count == 0) return null;

            var rested = player.GetSEMan()?.GetStatusEffect(StringExtensionMethods.GetStableHashCode("Rested")) as SE_Rested;
            bool isRested = rested != null;
            int comfort = isRested ? SERestedPatch.GetComfortLevel(rested) : SERestedPatch.GetPlayerComfort(player);
            int activeSlots = PowerCalculator.GetActiveSlots(comfort);
            int activeCount = isRested ? Math.Min(attunedEntries.Count, activeSlots) : 0;

            var rows = new List<(string Label, string FormattedValue)>();

            string statusVal = isRested
                ? $"{activeCount}/{activeSlots} Active (Comfort {comfort} • {ModConfig.ProgressionType.Value} Model)"
                : $"Inactive (Requires Rested • Comfort {comfort})";

            rows.Add(("Attunement Status", statusVal));

            // 1. Active Rites
            if (activeCount > 0)
            {
                rows.Add(("<color=#FFD700><b>Active Rites:</b></color>", string.Empty));
                for (int i = 0; i < activeCount; i++)
                {
                    var entry = attunedEntries[i];
                    if (!RiteDatabase.TryGetRite(entry.PrefabName, out TrophyRite rite)) continue;

                    float slotPct = PowerCalculator.GetSlotPercent(i, comfort);
                    string slotName = i == 0 ? "Anchor" : $"Slot {i + 1}";
                    string desc = rite.GetFormattedDescription(comfort, i);

                    rows.Add(($"• <color=#00FFFF>{rite.DisplayName}</color> ({rite.CreatureName}) <color=#FFD700>[{slotName}: {slotPct:0.#}%]</color>", desc));
                }
            }

            // 2. Inactive / Stored Rites (grayed out completely)
            int inactiveCount = attunedEntries.Count - activeCount;
            if (inactiveCount > 0)
            {
                string inactiveHeader = isRested
                    ? "<color=#808080><b>Inactive Rites (Requires Higher Comfort):</b></color>"
                    : "<color=#808080><b>Inactive Rites (Requires Rested):</b></color>";

                rows.Add((inactiveHeader, string.Empty));

                for (int i = activeCount; i < attunedEntries.Count; i++)
                {
                    var entry = attunedEntries[i];
                    if (!RiteDatabase.TryGetRite(entry.PrefabName, out TrophyRite rite)) continue;

                    string reason = isRested
                        ? $"Slot {i + 1} • Requires Comfort {AttunementManager.GetRequiredComfortForSlot(i)}"
                        : (i < activeSlots ? $"Slot {i + 1} • Requires Rested" : $"Slot {i + 1} • Requires Rested & Comfort {AttunementManager.GetRequiredComfortForSlot(i)}");

                    string desc = rite.GetBaseDescription();
                    rows.Add(($"<color=#757575>• {rite.DisplayName} ({rite.CreatureName}) [{reason}]: {desc}</color>", string.Empty));
                }
            }

            // 3. Set Synergies (separate line per bonus)
            if (isRested && activeCount > 0)
            {
                var activeSetCounts = AttunementManager.GetActiveSetCounts(player);
                bool hasSetHeader = false;

                foreach (var kvp in activeSetCounts)
                {
                    if (SetDatabase.TryGetSet(kvp.Key, out TrophySet set))
                    {
                        int pieces = kvp.Value;
                        if (pieces >= 2)
                        {
                            if (!hasSetHeader)
                            {
                                rows.Add(("<color=#FFD700><b>Active Set Synergies:</b></color>", string.Empty));
                                hasSetHeader = true;
                            }

                            rows.Add(($"• <color=#00FFFF>{set.Name}</color> ({pieces}/{set.Members.Length} Pieces)", string.Empty));

                            if (set.TwoPieceBonus != null)
                            {
                                rows.Add(("    (2pc) Bonus", set.TwoPieceBonus));
                            }

                            if (set.ThreePieceBonus != null)
                            {
                                if (pieces >= 3)
                                {
                                    rows.Add(("    (3pc) Bonus", set.ThreePieceBonus));
                                }
                                else
                                {
                                    rows.Add(($"<color=#757575>    (3pc) Bonus: {set.ThreePieceBonus} [Requires 3]</color>", string.Empty));
                                }
                            }

                            if (set.FourPieceBonus != null)
                            {
                                if (pieces >= 4)
                                {
                                    rows.Add(("    (4pc) Bonus", set.FourPieceBonus));
                                }
                                else
                                {
                                    rows.Add(($"<color=#757575>    (4pc) Bonus: {set.FourPieceBonus} [Requires 4]</color>", string.Empty));
                                }
                            }
                        }
                    }
                }
            }

            return rows;
        }
    }
}
