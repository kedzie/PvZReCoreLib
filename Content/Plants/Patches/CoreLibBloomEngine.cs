using System.Runtime.CompilerServices;
using BloomEngine.Config;
using BloomEngine.Config.Inputs.Base;
using BloomEngine.ModMenu;
using MelonLoader;

namespace PvZReCoreLib.Content.Plants.Patches;

// The ONLY file that touches BloomEngine types (the in-game mod menu, an optional dependency). Called from
// ConveyorSettings.Init (after VasebreakerSettings.Init) inside a try/catch, only when the BloomEngine assembly is
// loaded, and marked NoInlining, so nothing here is compiled by the runtime - and BloomEngine never resolved -
// when it is not installed. Same pattern as MoreYetis. A mod has one page, so every CoreLib setting is on it.
internal static class CoreLibBloomEngine
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static (Func<int> chance, Func<int> zombieShare, Func<int> speed, Func<int> zomboss) Register(MelonMod mod, int plantDefault, int zombieDefault, int speedDefault, int zombossDefault,
        Action<int> plantApplied, Action<int> zombieApplied, Action<int> speedApplied, Action<int> zombossApplied)
    {
        var chance = ConfigService.CreateFloat("Belt: custom plants (%)",
            "Conveyor belt: the percent of drops that are a custom plant (the PvZ2 plants of Complete Collection 2 and other mods'). 0 = never.",
            plantDefault, 0f, 100f);
        var share = ConfigService.CreateFloat("Belt: zombie cards (%)",
            "Conveyor belt: the percent of drops that are a hypnotized zombie card. 0 = never. What is left of the 100% after these two is the level's own plants.",
            zombieDefault, 0f, 100f);
        var boss = ConfigService.CreateFloat("Belt: Zomboss (%)",
            "Conveyor belt: the percent of drops that are the hypnotized Dr. Zomboss card. 0 = never.",
            zombossDefault, 0f, 100f);
        var speed = ConfigService.CreateFloat("Belt: speed (x)",
            "Conveyor belt: how many times faster packets drop. 1 = the game's own pace.",
            speedDefault, 1f, 100f);

        chance.WithOnValueApplied(value => plantApplied((int)Math.Round(value)));
        share.WithOnValueApplied(value => zombieApplied((int)Math.Round(value)));
        speed.WithOnValueApplied(value => speedApplied((int)Math.Round(value)));
        boss.WithOnValueApplied(value => zombossApplied((int)Math.Round(value)));

        var vasePlants = ConfigService.CreateFloat("Vasebreaker: custom plants (%)",
            "Vasebreaker: the percent of the seed vases that hold a custom plant. 0 = never.",
            VasebreakerSettings.PlantPercent, 0f, 100f);
        var vaseZombies = ConfigService.CreateFloat("Vasebreaker: zombie cards (%)",
            "Vasebreaker: the percent of the seed vases that hold a hypnotized zombie card. 0 = never. The rest keep the level's own seeds.",
            VasebreakerSettings.ZombiePercent, 0f, 100f);
        var vaseBig = ConfigService.CreateFloat("Vasebreaker: big zombies (%)",
            "Vasebreaker: how often a Gargantuar or a flag horde turns up among the zombie cards, compared with any other card. 0 = never, 100 = as often. The Giga Gargantuar is a quarter of this.",
            VasebreakerSettings.BigPercent, 0f, 100f);
        var vaseAdventure = ConfigService.CreateBool("Vasebreaker: Adventure too",
            "Vasebreaker: also change the vases of the Adventure level, not only the Vasebreaker puzzles and Endless.",
            VasebreakerSettings.Adventure);

        vasePlants.WithOnValueApplied(value => VasebreakerSettings.SetPlantPercent((int)Math.Round(value)));
        vaseZombies.WithOnValueApplied(value => VasebreakerSettings.SetZombiePercent((int)Math.Round(value)));
        vaseBig.WithOnValueApplied(value => VasebreakerSettings.SetBigPercent((int)Math.Round(value)));
        vaseAdventure.WithOnValueApplied(value => VasebreakerSettings.SetAdventure(value));

        var presents = ConfigService.CreateFloat("Zen Garden: plant presents (x)",
            "How many times more often zombies drop one of the game's plant presents. 1 = the game's own odds. Your garden still needs room.",
            ZenGardenSettings.Presents, 1f, 100f);
        var gardenPlants = ConfigService.CreateFloat("Zen Garden: custom presents (x)",
            "Bonus presents holding a custom plant, on top of the game's. 1 = about as many as the game's own, 0 = none.",
            ZenGardenSettings.CustomPresents, 0f, 100f);
        var help = ConfigService.CreateBool("Zen Garden: help collect all",
            "A present holding a plant you already have gets one you are missing (from the same area) instead.",
            ZenGardenSettings.HelpCollection);

        presents.WithOnValueApplied(value => ZenGardenSettings.SetPresents((int)Math.Round(value)));
        gardenPlants.WithOnValueApplied(value => ZenGardenSettings.SetCustomPresents((int)Math.Round(value)));
        help.WithOnValueApplied(value => ZenGardenSettings.SetHelpCollection(value));

        ModMenuService.CreateEntry(mod)
            .AddDisplayName("CoreLib")
            .AddDescription("Custom plants and hypnotized zombie cards on conveyor belts (including the Dr. Zomboss fight), in Vasebreaker vases, and in the Zen Garden.")
            .AddConfigInputs(new BaseConfigInput[] { chance, share, boss, speed, vasePlants, vaseZombies, vaseBig, vaseAdventure, presents, gardenPlants, help })
            .Register();

        // Bring the Vasebreaker file in line with what the menu holds from the start (BloomEngine keeps its own saved value).
        VasebreakerSettings.SetPlantPercent((int)Math.Round(vasePlants.Value));
        VasebreakerSettings.SetZombiePercent((int)Math.Round(vaseZombies.Value));
        VasebreakerSettings.SetBigPercent((int)Math.Round(vaseBig.Value));
        VasebreakerSettings.SetAdventure(vaseAdventure.Value);

        ZenGardenSettings.SetPresents((int)Math.Round(presents.Value));
        ZenGardenSettings.SetCustomPresents((int)Math.Round(gardenPlants.Value));
        ZenGardenSettings.SetHelpCollection(help.Value);

        return (() => (int)Math.Round(chance.Value), () => (int)Math.Round(share.Value), () => (int)Math.Round(speed.Value), () => (int)Math.Round(boss.Value));
    }
}
