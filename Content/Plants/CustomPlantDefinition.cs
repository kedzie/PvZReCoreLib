using Il2CppInterop.Runtime.Injection;
using Il2CppReloaded.Data;
using Il2CppReloaded.Gameplay;
using Il2CppSource.Utils;
using MelonLoader;
using PvZReCoreLib.Content.Common.Skins;
using PvZReCoreLib.Content.Common.Skins.SkinDataTypes;
using PvZReCoreLib.Content.Common.Skins.SkinDataTypes.subtypes;
using PvZReCoreLib.Content.Plants.Mint;
using PvZReCoreLib.Util;
using UnityEngine;
using UnityEngine.AddressableAssets;
using Guid = Il2CppSystem.Guid;
using Type = Il2CppSystem.Type;

namespace PvZReCoreLib.Content.Plants;

[RegisterTypeInIl2Cpp]
public class CustomPlantDefinition : PlantDefinition
{
    #region Variables

    public int m_health = 300;
    public MintFamily m_mintFamily = MintFamily.None;

    // Native Board.CanPlantAt hardcodes its own ground-only rejection
    // (PlantingReason.NeedsGround) against a fixed list of vanilla SeedTypes
    // (Potato Mine, Spikeweed, etc.) the same way Plant.IsSpiky() does - no
    // data field to opt a custom plant into it, so a custom SeedType would
    // otherwise be plantable on lilypads/water regardless. Set true for a
    // plant that needs to burrow into actual ground (see
    // Board_CanPlantAt_RequiresGround_Patch in PlantPatches.cs).
    public bool m_requiresGround = false;


    // A plant that makes no sense on a roof level: one that has to burrow into real ground, or that shoots or
    // rolls straight along the lane, where the roof's slope stops it (lobbers are fine). Conveyor belts do not
    // drop it while the level has a roof (the Dr. Zomboss fight, for one). A plant with m_requiresGround is
    // treated the same way. It does not stop the plant being planted by hand.
    public bool m_notOnRoof = false;

    // Never comes out of a Vasebreaker vase: it makes or spends sun, which a vase level does not have (see
    // Patches/VasebreakerPatches.cs). It does not stop the plant being planted by hand.
    public bool m_notInVase = false;

    // --- sharing a tile (all of it is read by PlantTiles) -------------------------------------------------------------

    // Does the plant fill its tile, and if not which layer is it in (see TileLayer)? m_layer is what a planting gets;
    // LayerOf may answer differently for a plant in another state (Bombegranate's seed clusters are Ground).
    public TileLayer m_layer = TileLayer.Fill;

    public virtual TileLayer LayerOf(Plant plant)
    {
        return m_layer;
    }

    // Planting it on itself: stacks up to this many (PvZ2 "CanPlantAgainToUpgrade", e.g. Peapod; 1 = not stackable; the
    // controller reads StackCount and hears OnStackedOn)...
    public int m_maxStack = 1;

    // ...or repairs a damaged one (Wall-nut first aid: health below two thirds). Otherwise, or when neither applies, it is
    // Plant Food if one is registered (PlantFood.Register).
    public bool m_healsOnReplant = false;

    // A plant only another plant makes (a force field's segment): never offered in the seed chooser, the almanac, a conveyor
    // belt or a vase.
    public bool m_internal = false;

    // A nut (Wall-nut, Tall-nut and the like): zombies that need a nut to act on - the Ladder
    // Zombie places its ladder on one - treat this plant as a Wall-nut for that. The game keys
    // that on the literal seed types Wallnut/Tallnut/Pumpkinshell, so a custom nut would otherwise
    // be chewed through instead of climbed. See Zombie_CanTargetPlant_Patch (PlantPatches.cs).
    public bool m_countsAsNut = false;

    public string m_description = "";

    public AssetReferenceSprite m_almanacBackground;

    // Optional: the almanac illustration, when it should be something other than the seed packet
    // image (which is what every plant used before this existed). Null = use the seed packet image.
    // Zombie cards point this at the game's own zombie almanac art.
    public AssetReferenceSprite m_almanacThumbnail;

    // Set when something the plant cannot do without (its packet picture or its model's bundle) is not there:
    // RegisterCustomPlant then leaves it out.
    public string m_missingAsset;

    #endregion
    
    public CustomPlantDefinition(IntPtr pointer) : base(pointer)
    {
        PlantDefinition peashooterDef = ReloadedUtils.GetPlantDefinition(SeedType.Peashooter);

        m_seedType = CustomContentRegistry.RequestFreeSeedType();
        m_animationType = ReanimationType.Peashooter;
        m_packetIndex = (int)m_seedType;
        
        m_versusImage = null;
        m_chinaPlantImage = null;

        m_preview = null;

        m_chinaPreviewSprite = null;

        m_prefab = PersistentStorage.Store(new AssetReferenceGameObject(peashooterDef.m_prefab.m_AssetGUID)); // ! Needs to be redone
        m_preorderGameObject = null;
        m_chinaGameObject = null;
        
        m_previewSpriteOffset = Vector2.zero;
        m_previewSpriteScale = 1f;
        
        m_easterEggGameObject = null;
        m_easterEggChance100 = 0;
    }
    
    public CustomPlantDefinition() : base(ClassInjector.DerivedConstructorPointer<CustomPlantDefinition>()) => ClassInjector.DerivedConstructorBody(this);
    
    public virtual Type GetCustomBehaviorType()
    {
        return null;
    }
    
    private void SetTextLocal(string text, bool localize, string fieldName)
    {
        string n = text;
        if (!localize)
        {
            n = "[RAW]" + text;
        }
        
        PersistentStorage.Assign(this, fieldName, n);
    }

    public void SetSeedPacketImage(string assetBundleId, string assetPath)
    {
        m_plantImage = PersistentStorage.Store(new AssetReferenceSprite(Guid.NewGuid().ToString()));
        RegistryBridge.RegisterPacketSpriteFromAssetBundle(assetBundleId, assetPath, m_plantImage.m_AssetGUID);
        RequireLoaded(m_plantImage, assetPath);
    }
    
    public void SetPreviewImage(string assetBundleId, string assetPath)
    {
        m_previewSprite = PersistentStorage.Store(new AssetReferenceSprite(Guid.NewGuid().ToString()));
        RegistryBridge.RegisterSpriteFromAssetBundle(assetBundleId, assetPath, keyOverride: m_previewSprite.m_AssetGUID, pivot: new Vector2(0, 1));
        RequireLoaded(m_previewSprite, assetPath);
    }

    public void SetName(string text, bool localize = true)
    {
        SetTextLocal(text, localize, nameof(m_plantName));
    }
    public void SetTooltip(string text, bool localize = true)
    {
        SetTextLocal(text, localize, nameof(m_plantToolTip));
    }
    public void SetDescription(string text, bool localize = true)
    {
        string n = text;
        if (!localize)
        {
            n = "[RAW]" + text;
        }

        m_description = n;
    }

    public void RegisterSkin(IPlantSkin skinType)
    {
        SkinRegistry.RegisterPlantSkin(skinType);

        // The model is only loaded when the plant goes down, so check its bundle now.
        if (skinType is SpriteRendererSkin skin && !RegistryBridge.HasAssetBundle(skin.AssetBundleId))
        {
            m_missingAsset ??= skin.SkinPrefabId;
        }

        if (string.IsNullOrEmpty(m_defaultSkin))
        {
            PersistentStorage.Assign(this, nameof(m_defaultSkin), skinType.GetSkinId());
        }
    }
    
    public void SetAlmanacBackground(string assetBundleId, string assetPath)
    {
        m_almanacBackground = PersistentStorage.Store(new AssetReferenceSprite(Guid.NewGuid().ToString()));
        RegistryBridge.RegisterSpriteFromAssetBundle(assetBundleId, assetPath, keyOverride: m_almanacBackground.m_AssetGUID);

        // Only decoration: without it the plant still works, on a blank almanac page.
        if (!PreloadedAssetProvider.PreloadedAssets.ContainsKey(m_almanacBackground.m_AssetGUID))
        {
            m_almanacBackground = PersistentStorage.EmptySpriteRef;
        }
    }

    private void RequireLoaded(AssetReferenceSprite sprite, string assetPath)
    {
        if (!PreloadedAssetProvider.PreloadedAssets.ContainsKey(sprite.m_AssetGUID))
        {
            m_missingAsset ??= assetPath;
        }
    }
}

[RegisterTypeInIl2Cpp]
public class CustomAlmanacEntryData : AlmanacEntryData
{
    public string m_descriptionHeader;
    
    public CustomAlmanacEntryData(IntPtr pointer) : base(pointer)
    {
    }
    
    public CustomAlmanacEntryData() : base(ClassInjector.DerivedConstructorPointer<CustomAlmanacEntryData>())
    {
        ClassInjector.DerivedConstructorBody(this);
    }

    public void LoadFrom(CustomPlantDefinition plantDef)
    {
        SetTextLocal(plantDef.m_plantName, false, nameof(m_entryName));
        SetTextLocal(plantDef.m_description, false, nameof(m_entryDescription));
        m_descriptionHeader = plantDef.m_plantToolTip;

        if (plantDef.m_refreshTime > 3000)
        {
            SetTextLocal("Very Slow", false, nameof(m_entryRecharge));
        }
        else if (plantDef.m_refreshTime > 2000)
        {
            SetTextLocal("Slow", false, nameof(m_entryRecharge));
        }
        else if (plantDef.m_refreshTime > 1000)
        {
            SetTextLocal("Medium", false, nameof(m_entryRecharge));
        }
        else
        {
            SetTextLocal("Fast", false, nameof(m_entryRecharge));
        }

        m_entryThumbnail = PersistentStorage.EmptySpriteRef;
        m_entryThumbnailBackground = PersistentStorage.EmptySpriteRef;
        
        m_entrySunCost = plantDef.m_seedCost;

        // AssetRefUtil.CloneSprite == new AssetReferenceSprite(guid) plus the sub-object name, which
        // is empty for every bundle sprite (so unchanged for them) but required for the game's own
        // atlas sprites (zombie cards).
        m_entryPortrait = AssetRefUtil.CloneSprite(plantDef.m_plantImage);
        
        m_entryThumbnail = AssetRefUtil.CloneSprite(plantDef.m_almanacThumbnail ?? plantDef.m_plantImage);
        m_entryThumbnailBackground = AssetRefUtil.CloneSprite(plantDef.m_almanacBackground ?? PersistentStorage.EmptySpriteRef);

        m_entryType = AlmanacEntryType.Plant;
        m_seedType = plantDef.m_seedType;
        m_zombieType = ZombieType.Invalid;
    }

    private void SetTextLocal(string text, bool localize, string fieldName)
    {
        string n = text;
        if (!localize)
        {
            n = "[RAW]" + text;
        }
        
        PersistentStorage.Assign(this, fieldName, n);
    }
}