using HarmonyLib;
using Il2CppReloaded;
using Il2CppReloaded.Data;
using Il2CppReloaded.Gameplay;
using Il2CppReloaded.Services;
using Il2CppReloaded.TreeStateActivities;
using Il2CppSource.Controllers;
using Il2CppSource.Utils;
using PvZReCoreLib.Content.Common.Data;
using PvZReCoreLib.Content.Plants.Behavior;
using PvZReCoreLib.Content.Plants.Behavior.CoreBehavior;
using PvZReCoreLib.Content.Plants.Mint;
using PvZReCoreLib.Util;
using UnityEngine;
using Object = UnityEngine.Object;
using Type = Il2CppSystem.Type;

namespace PvZReCoreLib.Content.Plants.Patches;

[HarmonyPatch(typeof(Plant), nameof(Plant.PlantInitialize))]
public class Plant_PlantInitialize_Patch
{
    private static int _failureLogs;

    // Diagnostic only: names the seed when the game cannot build a plant's model. Such a plant stays
    // on the board half-made and throws on every tick afterwards. A void finalizer does not swallow
    // the exception.
    public static void Finalizer(System.Exception __exception, Plant __instance, int theGridX, int theGridY,
        SeedType theSeedType, SeedType theImitaterType)
    {
        if (__exception == null || _failureLogs >= 30)
        {
            return;
        }

        _failureLogs++;
        string mode = "unknown";
        try
        {
            var app = __instance.mApp;
            mode = $"{app.GameMode} (versus {app.IsVersusMode()}, coop {app.IsCoopMode()}, I-Zombie {app.IsIZombieLevel()})";
        }
        catch (System.Exception)
        {
            // the plant may be too incomplete to ask
        }

        MelonLoader.MelonLogger.Warning($"[CoreLib][PlantInitFail] seed {theSeedType} ({(int)theSeedType}), imitater {theImitaterType} " +
                                        $"({(int)theImitaterType}), tile ({theGridX},{theGridY}), mode {mode}: {__exception.Message.Split('\n')[0]}");
    }

    public static void Postfix(ref Plant __instance)
    { 
        if (ReplantedGet.TreeStateManager().Active.name == "AmanacPlants")
        {
            return;
        }
        
        UniqueIdExtension uniqueIdExt = UniqueIdExtension.GetOrCreateExtension<UniqueIdExtension>(__instance);
        uniqueIdExt.RandomizeUniqueId();
        
        PlantExtension ext = PlantExtension.GetOrCreateExtension<PlantExtension>(__instance.mController.gameObject);
        ext.source = __instance;
        
        MintFamily mintFamily = MintFamily.None;
        Type behaviorType = null;
        
        PlantDefinition plantDef = AppCore.GetService<IDataService>().Cast<DataService>().GetPlantDefinition(__instance.mSeedType);
        if (CustomContentRegistry.IsValidCustomPlantType(__instance.mSeedType))
        {
            try
            {
                if(plantDef.TryCast<CustomPlantDefinition>() is { } customDef)
                {
                    __instance.mPlantMaxHealth = customDef.m_health;
                    __instance.mPlantHealth = customDef.m_health;
                
                    mintFamily = customDef.m_mintFamily;
                    behaviorType = customDef.GetCustomBehaviorType();
                }
            }
            catch (Exception e)
            {
                MelonLoader.MelonLogger.Error($"Error initializing custom plant {__instance.mSeedType}: {e}");
            }
        }
        else
        {
            mintFamily = MintUtils.GetMintFamilyForBasePlants(__instance.mSeedType);
            behaviorType = CorePlantBehaviorUtils.GetBehaviorType(__instance.mSeedType);
        }
        
        if (behaviorType != null)
        {
            try
            {
                CustomPlantBehaviorController comp;
                if (__instance.mController.gameObject.TryGetComponent(out CustomPlantBehaviorController existingComp))
                {
                    comp = existingComp;
                    comp.Reset();
                }
                else
                {
                    comp = __instance.mController.gameObject.AddComponent(behaviorType).Cast<CustomPlantBehaviorController>();
                }
                
                comp.mPlant.Value = __instance;
                comp.mBoard.Value = __instance.mBoard;
                comp.mPlantDefinition.Value = plantDef;
                    
                comp.PostInitialize();
                // A potted plant only stands there. Some controllers also run their own Unity Update (the one-shot plants), which the
                // out-of-play checks do not stop: in the Zen Garden Gold Bloom burst and left its pot empty.
                comp.enabled = __instance.mApp?.GameMode != GameMode.ChallengeZenGarden;

                ext.CustomBehaviorController = comp;
            }
            catch (Exception e)
            {
                MelonLoader.MelonLogger.Error($"Error adding custom behavior to plant {__instance.mSeedType}: {e}");
            }
        }

        if (mintFamily != MintFamily.None)
        {
            try
            {
                Type mintFamilyControllerType = MintUtils.GetMintFamilyControllerType(mintFamily);
                if (mintFamilyControllerType != null)
                {
                    MintFamilyBehaviorController comp;
                    if (__instance.mController.gameObject.TryGetComponent(out MintFamilyBehaviorController existingComp))
                    {
                        comp = existingComp;
                        comp.Reset();
                    }
                    else
                    {
                        comp = __instance.mController.gameObject.AddComponent(mintFamilyControllerType).Cast<MintFamilyBehaviorController>();
                    }
                    
                    comp.mPlant.Value = __instance;
                    comp.mBoard.Value = __instance.mBoard;
                    comp.mMintFamily = mintFamily;
                    comp.PostInitialize();
                    comp.enabled = __instance.mApp?.GameMode != GameMode.ChallengeZenGarden;

                    ext.MintFamilyBehaviorController = comp;
                }
            }
            catch (Exception e)
            {
                MelonLoader.MelonLogger.Error($"Error adding mint family behavior to plant {__instance.mSeedType}: {e}");
            }
        }
    }
}

[HarmonyPatch(typeof(Board), nameof(Board.PostDeserialize))]
public class Board_PostDeserialize_ReattachCustomPlantBehavior_Patch
{
    // Plant.PlantInitialize is what normally attaches CustomPlantBehaviorController
    // (see Plant_PlantInitialize_Patch above) - but restoring a save game rebuilds
    // Plant instances through Board's own deserialize/PostDeserialize path, which
    // never calls PlantInitialize. Result: every custom plant that was already on
    // the board when the save was written comes back with its sprite/skin showing
    // fine (that's driven by a separate, more general skin hook) but with zero
    // custom behavior attached - it just sits there and gets eaten, since nothing
    // is left to drive its attacks/production. This reattaches the missing
    // component without touching anything PlantInitialize would normally reset
    // (health, unique id) - those already came back correctly through the plant's
    // own deserialized fields, and stomping them here would undo the restore
    // instead of fixing it.
    public static void Postfix(Board __instance)
    {
        if (__instance == null || __instance.m_plants == null)
        {
            return;
        }

        foreach (var item in __instance.m_plants.m_list)
        {
            var plant = item.mItem;
            if (plant == null || plant.mController == null || plant.mController.gameObject == null)
            {
                continue;
            }

            if (!CustomContentRegistry.IsValidCustomPlantType(plant.mSeedType))
            {
                continue;
            }

            if (plant.mController.gameObject.TryGetComponent(out CustomPlantBehaviorController _))
            {
                // Already attached - some other path (e.g. planted fresh after
                // load) already handled this one. Don't Reset() an
                // already-correct controller.
                continue;
            }

            try
            {
                PlantDefinition plantDef = AppCore.GetService<IDataService>().Cast<DataService>().GetPlantDefinition(plant.mSeedType);
                if (plantDef.TryCast<CustomPlantDefinition>() is not { } customDef)
                {
                    continue;
                }

                Type behaviorType = customDef.GetCustomBehaviorType();
                if (behaviorType == null)
                {
                    continue;
                }

                PlantExtension ext = PlantExtension.GetOrCreateExtension<PlantExtension>(plant.mController.gameObject);
                ext.source = plant;

                var comp = plant.mController.gameObject.AddComponent(behaviorType).Cast<CustomPlantBehaviorController>();
                comp.mPlant.Value = plant;
                comp.mBoard.Value = plant.mBoard;
                comp.mPlantDefinition.Value = plantDef;
                comp.PostInitialize();
                comp.enabled = plant.mApp?.GameMode != GameMode.ChallengeZenGarden;
                ext.CustomBehaviorController = comp;

                if (customDef.m_mintFamily != MintFamily.None
                    && !plant.mController.gameObject.TryGetComponent(out MintFamilyBehaviorController _))
                {
                    Type mintFamilyControllerType = MintUtils.GetMintFamilyControllerType(customDef.m_mintFamily);
                    if (mintFamilyControllerType != null)
                    {
                        var mintComp = plant.mController.gameObject.AddComponent(mintFamilyControllerType).Cast<MintFamilyBehaviorController>();
                        mintComp.mPlant.Value = plant;
                        mintComp.mBoard.Value = plant.mBoard;
                        mintComp.mMintFamily = customDef.m_mintFamily;
                        mintComp.PostInitialize();
                        mintComp.enabled = plant.mApp?.GameMode != GameMode.ChallengeZenGarden;
                        ext.MintFamilyBehaviorController = mintComp;
                    }
                }
            }
            catch (Exception e)
            {
                MelonLoader.MelonLogger.Error($"Error reattaching custom plant behavior after deserialize for {plant.mSeedType}: {e}");
            }
        }
    }
}

// DO NOT re-add a Harmony patch on Plant.IsSpiky. It shipped in CoreLib 1.5/1.6 and crashed the
// game: the native function is only 17 bytes (cmp [rcx+70h],15h / je short / cmp [rcx+70h],2Eh /
// sete al / ret / mov al,1 / ret) and the detour breaks its short `je`, which is taken only for a
// vanilla Spikeweed. Any zombie evaluating a real Spikeweed through Zombie.CanTargetPlant /
// CheckSquish / FindCatapultTarget / SquishAllInSquare died with 0x80000003 at IsSpiky+0x12 (the
// int3 padding after the function = the je target + 4). Seven identical crash dumps, found via
// the Windows minidumps (native crashes never reach the MelonLoader log). Hooking a larger caller
// instead would avoid it; CustomPlantBehaviorController.IsSpiky() is currently unhooked.

// Lets a custom plant be untouchable by projectiles (a burrowed Snap Pea). Postfix only: it runs after the game found a plant to hit,
// and returns at once when there is none (the usual case), so it costs a null check per call. It never runs the native logic twice.
[HarmonyPatch(typeof(Projectile), nameof(Projectile.FindCollisionTargetPlant))]
public class Projectile_FindCollisionTargetPlant_Patch
{
    public static void Postfix(Projectile __instance, ref Plant __result)
    {
        // A shield takes what would have hit a plant on its tile, and stops a zombie's shot even where it stands alone.
        if (__result != null)
        {
            __result = PlantTiles.ShieldAt(__result.mBoard, __result.mPlantCol, __result.mRow) ?? __result;
        }
        else if (CustomContentRegistry.HasShieldPlants
                 && __instance.mProjectileType is ProjectileType.ZombiePea)
        {
            __result = PlantTiles.ShieldInPath(__instance.mBoard, __instance.mRow, __instance.mPosX);
        }

        var plant = __result;
        if (plant == null || plant.mController == null || plant.mController.gameObject == null)
        {
            return;
        }

        if (plant.mController.gameObject.TryGetComponent(out CustomPlantBehaviorController comp) && !comp.CanBeHitByProjectiles())
        {
            __result = null;
        }
    }
}

[HarmonyPatch(typeof(Zombie), nameof(Zombie.CanTargetPlant), new[] { typeof(Plant), typeof(ZombieAttackType) })]
public class Zombie_CanTargetPlant_Patch
{
    // Only intervenes (skips native) when the plant's own controller
    // explicitly vetoes being targeted; otherwise falls through to native
    // logic unchanged (default CanBeTargetedBy is true), which already
    // handles pools/ladders/flowerpots/IsSpiky correctly on its own. Safe for
    // vanilla plants that happen to have a CoreLib-managed behavior controller
    // (e.g. Spikeweed's SpikeweedBehaviorController) since "true" here means
    // "don't override," not a definitive answer that could clash with
    // native behavior.
    public static bool Prefix(Zombie __instance, Plant thePlant, ZombieAttackType theAttackType, ref bool __result, out SeedType __state)
    {
        __state = SeedType.None;

        if (thePlant == null)
        {
            return true;
        }

        // A shield on the tile is eaten first, and nothing behind it can be (PlantTiles.cs).
        if (PlantTiles.TryShieldRule(thePlant, theAttackType, out bool shieldRule))
        {
            __result = shieldRule;
            return false;
        }

        if (thePlant.mController == null || thePlant.mController.gameObject == null)
        {
            return true;
        }

        if (!thePlant.mController.gameObject.TryGetComponent(out CustomPlantBehaviorController comp))
        {
            return true;
        }

        if (comp.CanBeTargetedBy(theAttackType))
        {
            // A custom nut is judged as a Wall-nut by native (ladder placement and the "can't chew a
            // nut before it has a ladder" rule key on the literal seed type). Native reads
            // mSeedType and nothing else for that, so lend it the Wall-nut type for the duration of
            // this one call and put the real one back in the Postfix.
            if (CustomContentRegistry.IsValidCustomPlantType(thePlant.mSeedType)
                && CustomContentRegistry.GetCustomPlantDefinition(thePlant.mSeedType)?.TryCast<CustomPlantDefinition>() is { m_countsAsNut: true })
            {
                __state = thePlant.mSeedType;
                thePlant.mSeedType = SeedType.Wallnut;
            }

            return true;
        }

        __result = false;
        return false;
    }

    public static void Postfix(Plant thePlant, SeedType __state)
    {
        if (__state != SeedType.None && thePlant != null)
        {
            thePlant.mSeedType = __state;
        }
    }
}

// The one hook for "this plant cannot be squished" (CustomPlantBehaviorController.CanBeSquished / OnSquishPrevented). Plant.Squish only
// runs when something flattens a plant, so this is not a per-tick hook; plants without a CoreLib controller exit at the first check.
[HarmonyPatch(typeof(Plant), nameof(Plant.Squish))]
public class Plant_Squish_Patch
{
    public static bool Prefix(Plant __instance)
    {
        if (__instance == null || __instance.mDead)
        {
            return true;
        }

        // The hypnotized Zomboss' car lands on zombies, never on our plants (ZombieCards/HypnotizedZomboss.cs).
        if (ZombieCards.HypnotizedZomboss.Updating)
        {
            return false;
        }

        // A shield on the tile takes the smash or crush alone (PlantTiles.cs).
        if (PlantTiles.Spares(__instance))
        {
            return false;
        }

        if (__instance.mController == null || __instance.mController.gameObject == null)
        {
            return true;
        }

        if (!__instance.mController.gameObject.TryGetComponent(out CustomPlantBehaviorController comp))
        {
            return true;
        }

        if (comp.ActivePlantFood != null && comp.ActivePlantFood.TryAbsorbSquish())
        {
            return false;
        }

        if (comp.CanBeSquished())
        {
            return true;
        }

        comp.OnSquishPrevented();
        return false;
    }
}

[HarmonyPatch(typeof(Board), nameof(Board.CanPlantAt), new[] { typeof(int), typeof(int), typeof(SeedType) })]
public class Board_CanPlantAt_RequiresGround_Patch
{
    // Postfix, not Prefix - native CanPlantAt already handles plenty of other
    // rejection reasons (occupied square, not past the line, needs upgrade,
    // etc.) that must stay intact. This only adds the ground-only check on
    // top, and only overrides an otherwise-Ok result.
    public static void Postfix(Board __instance, int theGridX, int theGridY, SeedType theType, ref PlantingReason __result)
    {
        if (__result != PlantingReason.Ok)
        {
            return;
        }

        if (!CustomContentRegistry.IsValidCustomPlantType(theType))
        {
            return;
        }

        var plantDef = AppCore.GetService<IDataService>().Cast<DataService>().GetPlantDefinition(theType);
        if (plantDef.TryCast<CustomPlantDefinition>() is not { } customDef || !customDef.m_requiresGround)
        {
            return;
        }

        if (__instance.IsPoolSquare(theGridX, theGridY))
        {
            __result = PlantingReason.NeedsGround;
        }
    }
}

public class PlantPreviewWorkaround
{
    private static SeedType cachedOverride = SeedType.None;
    
    [HarmonyPatch(typeof(GameplayActivity), nameof(GameplayActivity.CreatePreviewController), new []{ typeof(SeedType), typeof(ReloadedObject) })]
    public class GameplayActivity_CreatePreviewController_Patch
    {
        public static bool Prefix(GameplayActivity __instance, ref SeedType seedType, ReloadedObject cursorPreview)
        {
            if (CustomContentRegistry.IsValidCustomPlantType(seedType))
            {
                cachedOverride = seedType;
                seedType = SeedType.Peashooter;
            }

            return true;
        }
    }
    
    [HarmonyPatch(typeof(PreviewController), nameof(PreviewController.Set), new [] { typeof(SeedType) })]
    public class PreviewController_Set_Patch
    {
        public static bool Prefix(PreviewController __instance, ref SeedType seedPacket)
        {
            if (cachedOverride != SeedType.None)
            {
                seedPacket = cachedOverride;
                cachedOverride = SeedType.None;
            }

            return true;
        }
    }
}