using Il2CppReloaded.Gameplay;
using MelonLoader;
using PvZReCoreLib.Content.Plants.Behavior;
using UnityEngine;

namespace PvZReCoreLib.Content.Plants;

// How a plant shares its tile (CustomPlantDefinition.m_layer / LayerOf).
public enum TileLayer
{
    Fill,     // takes the tile: the ordinary plant
    Over,     // goes over another plant (Pea Vine): the player puts it on any plant, one per tile
    Ground,   // lies on the tile (seed clusters): only code places it, and any plant may be planted there
    Shield,   // stands in front of the tile (a force field): only code places it, the game's own tile questions do not see it,
              // zombies eat it before anything else on the tile and it alone takes a smash or crush
}

// What planting a plant on a tile that already holds the same plant does.
public enum ReplantAction
{
    Nothing,  // refused, as in the native game
    Stack,    // m_maxStack: one more planting in the same plant (Peapod)
    Repair,   // m_healsOnReplant: a damaged one is healed to full (nuts)
    Feed,     // PlantFood.Register: Plant Food
}

// Everything about several plants on one tile, in one place. A definition says whether its plant fills the space (LayerOf) and
// what planting it on itself does (m_maxStack, m_healsOnReplant, PlantFood.Register); this class answers:
//
//   * may it be planted there      CanPlant       (the one addition to Board.CanPlantAt, Patches/PlantTilePatches.cs)
//   * what a new planting does     Resolve        (on its first update tick: the new plant hands itself over and goes)
//   * what zombies may eat         TryShieldRule  (Zombie.CanTargetPlant)   what a smash or crush takes: Spares (Plant.Squish)
//   * one plant making another     Spawn
//
// The native game still decides the rest: terrain, water, roof, pumpkins, lily pads and pots are untouched.
//
// A Shield plant is kept out of the native game's tile questions by the flag it already has for that: a plant a Bungee is
// lifting is "not on the ground" (Plant.NotOnGround: planting, the shovel, pumpkin and pot lookups and Bungees ignore it).
public static class PlantTiles
{
    // A nut shows cracks below two thirds: from there on it can be repaired.
    private const int DamagedNumerator = 2;
    private const int DamagedDenominator = 3;

    private const int Columns = 9;

    // Which tiles hold a Shield plant, one bit each, looked up at most once a frame.
    private static long shielded;
    private static int shieldFrame = -1;
    private static IntPtr shieldBoard;

    private static CustomPlantDefinition Definition(SeedType seedType)
    {
        return CustomContentRegistry.IsValidCustomPlantType(seedType)
            ? CustomContentRegistry.GetCustomPlantDefinition(seedType)?.TryCast<CustomPlantDefinition>()
            : null;
    }

    // --- what is on a tile ------------------------------------------------------------------------------------------------

    public static TileLayer LayerOf(Plant plant)
    {
        return Definition(plant.mSeedType)?.LayerOf(plant) ?? TileLayer.Fill;
    }

    // False for what leaves the tile free for a plant: layer plants, and the native pumpkin, lily pad and flower pot.
    public static bool FillsSpace(Plant plant)
    {
        return plant.mSeedType is not (SeedType.Pumpkinshell or SeedType.Lilypad or SeedType.Flowerpot)
               && LayerOf(plant) == TileLayer.Fill;
    }

    private static bool IsOn(Plant plant, int col, int row)
    {
        return plant != null && !plant.mDead && plant.mPlantCol == col && plant.mRow == row;
    }

    // The live plant of 'seedType' on tile (col, row) other than 'exclude' and in 'layer' (any when null), or null.
    public static Plant Find(Board board, int col, int row, SeedType seedType, Plant exclude = null, TileLayer? layer = null)
    {
        if (board?.m_plants == null)
        {
            return null;
        }

        foreach (var item in board.m_plants.m_list)
        {
            var other = item.mItem;
            if (IsOn(other, col, row) && other.mSeedType == seedType
                && (exclude == null || other.Pointer != exclude.Pointer)
                && (layer == null || LayerOf(other) == layer))
            {
                return other;
            }
        }

        return null;
    }

    // No plant at all on the tile (a Shield in front of it does not count).
    public static bool IsFree(Board board, int col, int row)
    {
        if (board?.m_plants == null)
        {
            return true;
        }

        foreach (var item in board.m_plants.m_list)
        {
            var other = item.mItem;
            if (IsOn(other, col, row) && LayerOf(other) != TileLayer.Shield)
            {
                return false;
            }
        }

        return true;
    }

    // --- planting ---------------------------------------------------------------------------------------------------------

    // True when planting 'seedType' on (col, row) would be Plant Food for the one there.
    public static bool WouldFeed(Board board, int col, int row, SeedType seedType)
    {
        return ActionFor(Find(board, col, row, seedType)) == ReplantAction.Feed;
    }

    // True when 'seedType' may go on a tile the native game calls occupied (PlantingReason.NotHere).
    public static bool CanPlant(Board board, int col, int row, SeedType seedType)
    {
        if (board?.m_plants == null)
        {
            return false;
        }

        var definition = Definition(seedType);
        var mine = definition?.m_layer ?? TileLayer.Fill;

        // The rule: one plant that fills the space, and any number that do not (one of each kind).
        bool occupied = false;
        bool filled = false;
        bool layered = false;
        Plant same = null;
        foreach (var item in board.m_plants.m_list)
        {
            var other = item.mItem;
            if (!IsOn(other, col, row))
            {
                continue;
            }

            occupied = true;
            var layer = LayerOf(other);
            filled |= FillsSpace(other);
            layered |= layer != TileLayer.Fill;
            if (other.mSeedType == seedType && layer == mine)
            {
                same = other;
            }
        }

        if (!occupied)
        {
            return false;
        }

        if (same != null)
        {
            return ActionFor(same) != ReplantAction.Nothing;
        }

        // A plant that goes over another one, or any plant where only layer plants (and the game's pumpkin, lily pad
        // or pot) made the game call the tile taken.
        return mine == TileLayer.Over || (layered && !filled);
    }

    // What planting 'existing' once more on its own tile does.
    public static ReplantAction ActionFor(Plant existing)
    {
        var definition = existing == null ? null : Definition(existing.mSeedType);
        if (definition == null)
        {
            return ReplantAction.Nothing;
        }

        if (definition.m_maxStack > 1 && StackCount(existing, definition.m_maxStack) < definition.m_maxStack)
        {
            return ReplantAction.Stack;
        }

        if (definition.m_healsOnReplant && IsDamaged(existing))
        {
            return ReplantAction.Repair;
        }

        return PlantFood.CanFeed(CustomPlantBehaviorController.GetFor(existing)) ? ReplantAction.Feed : ReplantAction.Nothing;
    }

    // How many plantings are in a stackable plant. Kept in the native Plant's mTargetX (no shooter uses it natively,
    // PlantInitialize sets it to -1 = one planting, and the game saves it).
    public static int StackCount(Plant plant, int max)
    {
        if (plant == null || max <= 1)
        {
            return 1;
        }

        int stored = plant.mTargetX;
        return stored >= 1 && stored <= max ? stored : 1;
    }

    public static bool IsDamaged(Plant plant)
    {
        return plant != null
               && !plant.mDead
               && plant.mPlantMaxHealth > 0
               && plant.mPlantHealth * DamagedDenominator < plant.mPlantMaxHealth * DamagedNumerator;
    }

    // First update tick of a plant: when it was planted onto the same plant it hands itself over (a stack, a repair or Plant
    // Food) and removes itself, so the seed is spent. True when it did (its update must be skipped).
    internal static bool Resolve(CustomPlantBehaviorController controller)
    {
        try
        {
            var plant = controller.Plant;
            var definition = plant == null || plant.mDead ? null : Definition(plant.mSeedType);
            if (definition == null)
            {
                return false;
            }

            var layer = definition.LayerOf(plant);
            if (layer == TileLayer.Shield)
            {
                TakeOffGround(plant);   // also one restored from a save
                return false;
            }

            // A plant in another layer than a planting gets (a seed cluster) was not planted by the player.
            if (layer != definition.m_layer)
            {
                return false;
            }

            var existing = Find(plant.mBoard, plant.mPlantCol, plant.mRow, plant.mSeedType, plant, layer);
            if (existing == null)
            {
                return false;
            }

            switch (ActionFor(existing))
            {
                case ReplantAction.Stack:
                    int count = StackCount(existing, definition.m_maxStack) + 1;
                    existing.mTargetX = count;
                    CustomPlantBehaviorController.GetFor(existing)?.OnStackedOn(count);
                    break;

                case ReplantAction.Repair:
                    existing.mPlantHealth = existing.mPlantMaxHealth;
                    break;

                case ReplantAction.Feed:
                    PlantFood.Start(CustomPlantBehaviorController.GetFor(existing));
                    break;

                default:
                    return false;   // CanPlantAt refuses this: leave it as the plant it is rather than eating the sun
            }

            controller.bMergedAway = true;
            plant.Die();
            return true;
        }
        catch (Exception e)
        {
            MelonLogger.Error($"[CoreLib] Planting on the same plant failed: {e}");
            return false;
        }
    }

    // --- one plant making another ------------------------------------------------------------------------------------------

    // A new 'seedType' on (col, row), whatever is there already. 'setup' runs before its first update: a definition whose
    // LayerOf depends on the plant's state (a seed cluster) gets that state here.
    public static Plant Spawn(Board board, int col, int row, SeedType seedType, Action<Plant> setup = null)
    {
        var plant = board?.AddPlant(col, row, seedType, SeedType.None, false, false);
        if (plant != null)
        {
            setup?.Invoke(plant);
            if (LayerOf(plant) == TileLayer.Shield)
            {
                TakeOffGround(plant);
                shieldFrame = -1;
            }
        }

        return plant;
    }

    private static void TakeOffGround(Plant plant)
    {
        plant.mOnBungeeState = PlantOnBungeeState.RisingWithBungee;
    }

    // --- eating, smashing, shots --------------------------------------------------------------------------------------------

    // The Shield plant in front of (col, row), or null. Cheap when there is none.
    public static Plant ShieldAt(Board board, int col, int row)
    {
        if (board?.m_plants == null || !CustomContentRegistry.HasShieldPlants)
        {
            return null;
        }

        if (shieldFrame != Time.frameCount || shieldBoard != board.Pointer)
        {
            shieldFrame = Time.frameCount;
            shieldBoard = board.Pointer;
            shielded = 0;
            foreach (var item in board.m_plants.m_list)
            {
                var plant = item.mItem;
                if (plant != null && !plant.mDead && CustomContentRegistry.IsShieldPlant(plant.mSeedType))
                {
                    shielded |= Bit(plant.mPlantCol, plant.mRow);
                }
            }
        }

        if ((shielded & Bit(col, row)) == 0)
        {
            return null;
        }

        foreach (var item in board.m_plants.m_list)
        {
            var plant = item.mItem;
            if (IsOn(plant, col, row) && CustomContentRegistry.IsShieldPlant(plant.mSeedType))
            {
                return plant;
            }
        }

        return null;
    }

    private static long Bit(int col, int row)
    {
        return col >= 0 && col < Columns && row >= 0 && row * Columns + col < 63 ? 1L << (row * Columns + col) : 0;
    }

    // Where a shield stands, only the shield can be chewed or driven into (never vaulted or given a ladder); false when there
    // is none and the game's own rule applies.
    internal static bool TryShieldRule(Plant plant, ZombieAttackType attack, out bool canTarget)
    {
        canTarget = false;
        var shield = ShieldAt(plant.mBoard, plant.mPlantCol, plant.mRow);
        if (shield == null)
        {
            return false;
        }

        canTarget = shield.Pointer == plant.Pointer && attack is ZombieAttackType.Chew or ZombieAttackType.DriveOver;
        return true;
    }

    // True for a plant a smash or crush does not reach, because a shield on its tile takes it.
    internal static bool Spares(Plant plant)
    {
        var shield = ShieldAt(plant.mBoard, plant.mPlantCol, plant.mRow);
        return shield != null && shield.Pointer != plant.Pointer;
    }

    // The shield a zombie's shot at board position 'x' of 'row' runs into, or null.
    internal static Plant ShieldInPath(Board board, int row, float x)
    {
        for (int col = Columns - 1; col >= 0; col--)
        {
            float left = board.GridToPixelX(col, row);
            if (x >= left && x <= left + 80f)
            {
                return ShieldAt(board, col, row);
            }
        }

        return null;
    }
}
