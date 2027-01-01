using System.Collections.Generic;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.InteropTypes.Fields;
using Il2CppReloaded;
using Il2CppReloaded.Characters;
using Il2CppReloaded.Data;
using Il2CppReloaded.Gameplay;
using Il2CppReloaded.Services;
using MelonLoader;
using PvZReCoreLib.Content.Common.Behavior;
using PvZReCoreLib.Content.Common.Skins;
using PvZReCoreLib.Content.Projectiles;
using UnityEngine;

namespace PvZReCoreLib.Content.Plants.Behavior;

[RegisterTypeInIl2Cpp]
public class CustomPlantBehaviorController : CustomBehaviorController
{
    #region Variables

    public Il2CppReferenceField<Plant> mPlant;
    public Plant Plant => mPlant.Value;
    
    public Il2CppReferenceField<PlantDefinition> mPlantDefinition;
    public PlantDefinition PlantDefinition => mPlantDefinition.Value;
    
    public bool bMintEffectActive = false;
    public bool bLaunchCounterFiredThisFrame = false;
    
    private float launchCounterCache;

    // Stackable plants (CustomPlantDefinition.m_maxStack > 1), see PlantTiles.cs.
    // bStackChecked: this plant's first update tick has run the "am I a duplicate planting that
    // must merge into the plant already on this tile" check. maxStackCache: m_maxStack, looked up
    // lazily (0 = not looked up yet).
    public bool bStackChecked = false;
    // Set on a duplicate planting that merged into the plant already on its tile (and removed
    // itself): its remaining update hooks for that tick are skipped.
    public bool bMergedAway = false;
    private int maxStackCache = 0;

    // The running Plant Food burst of this plant, null normally (see PlantFood.cs).
    public PlantFoodEffect ActivePlantFood;

    #endregion
    
    public CustomPlantBehaviorController(IntPtr pointer) : base(pointer)
    {
    }

    public static CustomPlantBehaviorController GetFor(Plant p)
    {
        if (p.mController is null || !p.mController.gameObject.TryGetComponent(out CustomPlantBehaviorController plantComp))
        {
            return null;
        }

        return plantComp;
    }
    
    // 1..m_maxStack: how many plantings this plant is made of (Peapod: its number of heads).
    // Always 1 for a plant that is not stackable. The value lives in the native Plant (mTargetX,
    // see PlantTiles) so it is saved with the board and survives a save/load.
    public int StackCount => PlantTiles.StackCount(Plant, MaxStack);

    public int MaxStack
    {
        get
        {
            if (maxStackCache <= 0)
            {
                maxStackCache = PlantDefinition != null && PlantDefinition.TryCast<CustomPlantDefinition>() is { } def
                    ? Math.Max(1, def.m_maxStack)
                    : 1;
            }

            return maxStackCache;
        }
    }

    // Called on the plant that stays, right after another planting of the same seed type was
    // merged into it (newCount = the new StackCount, 2..m_maxStack). The merged-in planting has
    // already been removed. Default is a no-op; switch the visuals/behaviour here or poll
    // StackCount.
    public virtual void OnStackedOn(int newCount)
    {
    }

    // True once the plant's skin (the sprite/Animator the custom animations run on) has been
    // applied. PlayAnimation requests made before that are silently dropped by the skin hook, so
    // a controller that wants a non-default clip from the start (e.g. a plant restored from a
    // save) should wait for this.
    public bool IsSkinApplied
    {
        get
        {
            var go = Plant?.mController?.gameObject;
            return go != null && PlantExtension.GetOrCreateExtension<PlantExtension>(go).CurrentSkin != null;
        }
    }

    #region Plant Calls
    
    public Action PreUpdateEvent;
    public virtual bool PrePlantUpdate()
    {
        bLaunchCounterFiredThisFrame = false;
        PreUpdateEvent?.Invoke(); 
        return true;
    }
    public Action PostUpdateEvent;
    public virtual void PostPlantUpdate()
    {
        PostUpdateEvent?.Invoke();
    }
    
    public Action PreUpdateProductionEvent;
    public virtual bool PreUpdateProduction()
    {
        launchCounterCache = Plant.mLaunchCounter;
        PreUpdateProductionEvent?.Invoke(); 
        return true;
    }
    public Action PostUpdateProductionEvent;
    public virtual void PostUpdateProduction()
    {
        if (Plant.mLaunchCounter > launchCounterCache)
        {
            OnLaunchCounterTriggered();    
        }
        
        PostUpdateProductionEvent?.Invoke();
    }
    
    public Action PreUpdateShooterEvent;
    public virtual bool PreUpdateShooter()
    {
        launchCounterCache = Plant.mLaunchCounter;
        PreUpdateShooterEvent?.Invoke();
        return true;
    }
    public Action PostUpdateShooterEvent;
    public virtual void PostUpdateShooter()
    {
        if (Plant.mLaunchCounter > launchCounterCache)
        {
            OnLaunchCounterTriggered();    
        }
        
        PostUpdateShooterEvent?.Invoke();
    }

    public Action OnLaunchCounterTriggeredEvent;
    public virtual void OnLaunchCounterTriggered()
    {
        bLaunchCounterFiredThisFrame = true;
        OnLaunchCounterTriggeredEvent?.Invoke();
    }

    // Called by an "ExecuteAttack" Animation Event baked on the plant's attack clip at the frame
    // the PAM marks as its launch frame (use_action), so the throw follows the game's animation
    // speed instead of a code-side timer. Default is a no-op.
    public virtual void OnAnimationAttackEvent()
    {
    }

    // Tap-to-act plants (see TapAimPatches.cs). The player taps the plant:
    //  * OnPlantTapped is called for every tap on the plant (instant plants: Coconut Cannon fires there).
    //  * A plant that overrides UsesTapAim() as true gets the Cob Cannon flow: while IsTapAimReady() the tap puts the game's own target
    //    cursor on the mouse, and the next tap on the lawn calls OnTapAimFired with that board pixel (a second tap on the plant, or
    //    anywhere left of the lawn, cancels as in the original). Defaults: no tap behaviour at all.
    public virtual void OnPlantTapped(int x, int y)
    {
    }

    public virtual bool UsesTapAim()
    {
        return false;
    }

    public virtual bool IsTapAimReady()
    {
        return false;
    }

    public virtual void OnTapAimFired(int targetX, int targetY)
    {
    }

    public Action OnMintEffectStartEvent;
    public virtual void OnMintEffectStart()
    {
        bMintEffectActive = true;
        OnMintEffectStartEvent?.Invoke();
    }
    public Action OnMintEffectEndEvent;
    public virtual void OnMintEffectEnd()
    {
        OnMintEffectEndEvent?.Invoke();
        bMintEffectActive = false;
    }

    // Backs the Zombie.CanTargetPlant Harmony patch (see PlantPatches.cs).
    // Lets a plant veto being eaten per attack type (Chew/DriveOver/Vault/
    // Ladder) - e.g. a hidden ambush plant that's untargetable while hidden
    // but a normal target once revealed. Default true means "don't
    // override, let native decide," so a vanilla plant that happens to have
    // a CoreLib-managed behavior controller (e.g. Spikeweed's
    // SpikeweedBehaviorController) is unaffected unless it explicitly
    // overrides this.
    //
    // There was previously also a Plant.IsSpiky() hook here for the full
    // Spikeweed/SpikeRock treatment (zombies walk over the plant entirely,
    // vehicles like Zomboni get destroyed on contact instead of squishing
    // it) - removed because its TryGetComponent<CustomPlantBehaviorController>
    // check caught vanilla plants with a CoreLib-managed controller too
    // (same category as above), and unlike this method, IsSpiky() has no
    // "don't override" default - intercepting it always returns a definitive
    // answer, so the base class's false silently broke real Spikeweed's
    // native true and let zombies eat it. If a genuine walk-over/vehicle-
    // destroying custom plant is needed again, it needs a narrower gate than
    // "has any CustomPlantBehaviorController" (e.g. checking
    // CustomContentRegistry.IsValidCustomPlantType(plant.mSeedType) too).
    public virtual bool CanBeTargetedBy(ZombieAttackType attackType)
    {
        return true;
    }

    // Whether a projectile (a Zombotany pea, a lobbed shot...) may hit this plant. False = the shot flies on as if the plant were not there,
    // e.g. while it is burrowed. One CoreLib postfix on Projectile.FindCollisionTargetPlant (Projectile_FindCollisionTargetPlant_Patch) asks
    // the controller of the plant the game picked, only when the game found a hit, so a plant needs no Harmony patch of its own.
    public virtual bool CanBeHitByProjectiles()
    {
        return true;
    }

    // Whether Plant.Squish may flatten this plant: the Gargantuar's smash (Zombie.SquishAllInSquare), the Zomboni's crush and the
    // Zombot's stomp all end in it. False = the squish does nothing (OnSquishPrevented is called instead); true (the default) = native
    // behaviour. One CoreLib patch (Plant_Squish_Patch) asks every custom plant here, so a plant needs no Harmony patch of its own.
    public virtual bool CanBeSquished()
    {
        return true;
    }

    // A squish was refused (CanBeSquished returned false): the place for a plant that turns it into something else (damage, a reaction).
    public virtual void OnSquishPrevented()
    {
    }

    // CURRENTLY UNHOOKED - nothing calls this. The Plant.IsSpiky Harmony patch that backed it
    // crashed the game on vanilla Spikeweed (see the note in PlantPatches.cs) and was removed in
    // CoreLib 1.7. Kept so plants that override it (e.g. Iceweed) still compile; the intended
    // effect (Zomboni destroyed by a custom spiky plant via Zombie.SquishAllInSquare, which calls
    // both Plant.IsSpiky() and Plant.Squish()) needs a hook on a larger caller instead.
    public virtual bool IsSpiky()
    {
        return false;
    }

    internal bool bLeftPlay;

    internal void LeavePlay()
    {
        if (!bLeftPlay)
        {
            bLeftPlay = true;
            OnLeftPlay();
        }
    }

    // The board left play while this plant stands on it: a Survival round is over (plants stay for the next), or the level
    // is. Called once. Whatever is not part of the plant itself goes here: a Plant Food burst, loose art.
    public virtual void OnLeftPlay()
    {
        if (ActivePlantFood is { OutlastsPlay: false })
        {
            PlantFood.Stop(this);
        }
    }

    public override void Reset()
    {
        base.Reset();

        PlantFood.Stop(this);
        bLeftPlay = false;
        bMintEffectActive = false;
        bLaunchCounterFiredThisFrame = false;
        bStackChecked = false;
        bMergedAway = false;
        maxStackCache = 0;
    }

    #endregion

    #region Helpers

    public Projectile SpawnProjectile(ProjectileType projectileType)
    {
        var renderOrder = Board.MakeRenderOrder(RenderLayer.Projectile, Plant.mRow, 1);
        return Board.AddProjectile(Plant.mX, Plant.mY, renderOrder, Plant.mRow, projectileType);
    }
    
    public void DamageZombie(Zombie theZombie, int damage, DamageFlags damageFlags, AudioClip hitSfx = null)
    {
        theZombie.TakeDamage(damage, damageFlags);

        if (hitSfx != null)
        {
            PlayAudio(hitSfx);
        }
    }

    public void PlayAudio(AudioClip sfx)
    {
        var audioSrv = AppCore.GetService<IAudioService>().Cast<AudioService>();
        var sfxVolume = AppCore.GetService<ISettingsService>().SoundEffectVolume;
        audioSrv.m_audioSources.GetAudioSource(Constants.Sound.SOUND_PLANT).m_audioSource.PlayOneShot(sfx, sfxVolume);
    }

    // Populated by plant defs, e.g. RegisterSoundPool("punch", jab1, jab2, ...).
    // Looked up by name from a baked Animation Event's string parameter
    // (see AnimationScripts.PlaySoundEvent) so one semantic event can pick a
    // random variant each time instead of always playing the same clip.
    private readonly Dictionary<string, List<AudioClip>> mSoundPools = new Dictionary<string, List<AudioClip>>();

    public void RegisterSoundPool(string eventName, params AudioClip[] clips)
    {
        mSoundPools[eventName] = new List<AudioClip>(clips);
    }

    public void OnAnimationSoundEvent(string eventName)
    {
        if (mSoundPools.TryGetValue(eventName, out var pool) && pool.Count > 0)
        {
            PlayAudio(pool[UnityEngine.Random.Range(0, pool.Count)]);
        }
    }

    // Lets SkinRegistry's PlayAnimation postfix tell "we asked for this" apart
    // from Plant.DoBlink()'s native forced PlayAnimation("idle") calls, which
    // both funnel through the exact same native method - see the postfix for
    // why that distinction matters. Safe as a plain static bool: Unity's
    // update loop is single-threaded and PlayAnimation calls are synchronous,
    // so there's never a window where two plants' calls could interleave.
    public static bool IsExecutingOwnPlayAnimation { get; private set; }

    public void PlayAnimation(string animation)
    {
        // The engine's own playback throws on "idle" for a custom plant (IndexOutOfRangeException in Spine's GetCurrent),
        // once per call: thousands of log lines from a plant that asks on every check. "idle" means the plant's resting
        // pose, so it is never passed on; the skin's Animator goes back to its default state instead.
        if (animation == "idle")
        {
            ReturnToDefaultState();
            return;
        }

        IsExecutingOwnPlayAnimation = true;
        try
        {
            Plant.mController.AnimationController.PlayAnimation(animation, CharacterTracks.NULL, 30, AnimLoopType.PlayOnce);
        }
        finally
        {
            IsExecutingOwnPlayAnimation = false;
        }
    }

    // The skin's Animator back to its default state (the idle of every plant whose default clip is its idle).
    public void ReturnToDefaultState()
    {
        var owner = Plant?.mController;
        if (owner == null)
        {
            return;
        }

        var skin = owner.AnimationController?.gameObject.transform.Find("SpriteRendererSkin/anim");
        var animator = skin != null ? skin.GetComponent<Animator>() : owner.gameObject.GetComponentInChildren<Animator>();
        if (animator != null && animator.enabled && !animator.GetCurrentAnimatorStateInfo(0).IsName("idle"))
        {
            animator.Rebind();
        }
    }

    // Caution: unconfirmed whether this actually changes what's rendered in
    // this codebase. Whatever visually plays back a requested animation
    // doesn't appear to be Unity's own autonomous Animator clock (see
    // IsCustomAnimationFinished's comment for the evidence) - Animator.speed
    // may therefore do nothing visible even though it's a real Unity API.
    // Also note it's a property of the whole Animator component, not the
    // individual state, so if it does anything it stays changed for
    // whatever this plant plays next too.
    public void PlayAnimation(string animation, float speedMultiplier)
    {
        PlayAnimation(animation);

        var animator = Plant.mController.gameObject.GetComponentInChildren<Animator>();
        if (animator != null)
        {
            animator.speed = speedMultiplier;
        }
    }

    // Caution, confirmed in-game (Tumbleweed): despite Unity genuinely
    // adding a real Animator to every custom plant's "anim" child
    // (PvZRipImporter), this method's normalizedTime-based completion check
    // does NOT reliably track what's actually rendered - a correctly-fast
    // visual playback finished, then this kept reporting "not finished" for
    // another 3-4 seconds. Whatever actually drives visible playback for a
    // PlayAnimation(...) call isn't Unity's own autonomous Animator clock, or
    // isn't reliably kept in sync with it. AnimationController.IsAnimationPlaying
    // (Spine-shaped, but apparently tracking the same clock that's actually
    // rendering) turned out to be the right completion signal instead - see
    // Tumbleweed's own comment for the fuller story. IsCustomAnimationActive
    // below is still fine to use (confirms *entry* into a state correctly),
    // this method specifically is the one now under suspicion for exit/
    // completion timing - don't reach for it without re-verifying in-game.
    //
    // "Not currently in this state" is ambiguous between "hasn't transitioned
    // in yet" and "already finished and moved on" - confirmed in practice as
    // a real bug: on some instances the transition into a just-requested
    // state doesn't land within the same tick PlayAnimation was called, so a
    // caller that starts polling IsCustomAnimationFinished immediately can
    // read "hasn't started" as "already finished" and fire early (no visible
    // animation, near-instant). Callers with a PlayAnimation-then-wait
    // sequence should gate on IsCustomAnimationActive(stateName) first, and
    // only start calling IsCustomAnimationFinished once that's confirmed true.
    public bool IsCustomAnimationActive(string stateName)
    {
        var animator = Plant.mController.gameObject.GetComponentInChildren<Animator>();
        return animator != null && animator.GetCurrentAnimatorStateInfo(0).IsName(stateName);
    }

    public bool IsCustomAnimationFinished(string stateName)
    {
        var animator = Plant.mController.gameObject.GetComponentInChildren<Animator>();
        if (animator == null)
        {
            return true;
        }

        var stateInfo = animator.GetCurrentAnimatorStateInfo(0);
        if (stateInfo.IsName(stateName))
        {
            return stateInfo.normalizedTime >= 1f && !animator.IsInTransition(0);
        }

        return !animator.IsInTransition(0);
    }

    #endregion
}

[HarmonyPatch(typeof(Plant), nameof(Plant.Update))]
public class Plant_PlantUpdate_Patch
{
    // The game calls Plant.Update in the seed chooser between Survival rounds (and level intros) too, and returns at
    // once there. A patch runs anyway: custom plants saw the preview zombies on the street and attacked them.
    public static bool IsOutOfPlay(Plant plant)
    {
        return plant.mIsOnBoard && plant.mApp != null
               && (plant.mApp.GameScene != GameScenes.Playing || plant.mApp.GameMode == GameMode.ChallengeZenGarden);
    }

    public static bool Prefix(ref Plant __instance)
    {
        if(__instance.mController == null || __instance.mController.gameObject == null)
        {
            return true;
        }

        if (IsOutOfPlay(__instance))
        {
            if (__instance.mController.gameObject.TryGetComponent(out CustomPlantBehaviorController waiting))
            {
                waiting.LeavePlay();
            }

            return true;
        }
        
        if(__instance.mController.gameObject.TryGetComponent(out CustomPlantBehaviorController customPlantBehavior))
        {
            customPlantBehavior.bLeftPlay = false;

            // First tick: a plant planted onto the same plant (a stack, a nut repair, Plant Food) hands itself over to the one
            // that is there and never runs (PlantTiles.cs).
            if (!customPlantBehavior.bStackChecked)
            {
                customPlantBehavior.bStackChecked = true;
                if (PlantTiles.Resolve(customPlantBehavior))
                {
                    return false;
                }

                // Armour from an earlier Plant Food, kept with the plant (a restored save).
                PlantFood.TryResume(customPlantBehavior);
                PlantFood.Preload(customPlantBehavior);
            }

            return customPlantBehavior.PrePlantUpdate();
        }

        return true;
    }
    
    public static void Postfix(ref Plant __instance)
    {
        if(__instance.mController == null || __instance.mController.gameObject == null || IsOutOfPlay(__instance))
        {
            return;
        }
        
        if(__instance.mController.gameObject.TryGetComponent(out CustomPlantBehaviorController customPlantBehavior))
        {
            if (customPlantBehavior.bMergedAway)
            {
                return;
            }

            // A Plant Food burst holds the plant's own behaviour; a lasting effect only adds to it.
            if (customPlantBehavior.ActivePlantFood is { } food)
            {
                PlantFood.Tick(customPlantBehavior);
                if (food.HoldsPlant)
                {
                    return;
                }
            }

            customPlantBehavior.PostPlantUpdate();
        }
    }
}

[HarmonyPatch(typeof(Plant), nameof(Plant.UpdateProductionPlant))]
public class Plant_PlantProductionUpdate_Patch
{
    public static bool Prefix(ref Plant __instance)
    {
        if(__instance.mController == null || __instance.mController.gameObject == null)
        {
            return true;
        }
        
        if(__instance.mController.gameObject.TryGetComponent(out CustomPlantBehaviorController customPlantBehavior))
        {
            return customPlantBehavior.ActivePlantFood is not { HoldsPlant: true } && customPlantBehavior.PreUpdateProduction();
        }

        return true;
    }
    
    public static void Postfix(ref Plant __instance)
    {
        if(__instance.mController == null || __instance.mController.gameObject == null)
        {
            return;
        }
        
        if(__instance.mController.gameObject.TryGetComponent(out CustomPlantBehaviorController customPlantBehavior))
        {
            if (customPlantBehavior.ActivePlantFood is not { HoldsPlant: true })
            {
                customPlantBehavior.PostUpdateProduction();
            }
        }
    }
}

[HarmonyPatch(typeof(Plant), nameof(Plant.UpdateShooter))]
public class Plant_PlantShooterUpdate_Patch
{
    public static bool Prefix(ref Plant __instance)
    {
        if(__instance.mController == null || __instance.mController.gameObject == null)
        {
            return true;
        }
        
        if(__instance.mController.gameObject.TryGetComponent(out CustomPlantBehaviorController customPlantBehavior))
        {
            return customPlantBehavior.ActivePlantFood is not { HoldsPlant: true } && customPlantBehavior.PreUpdateShooter();
        }

        return true;
    }
    
    public static void Postfix(ref Plant __instance)
    {
        if(__instance.mController == null || __instance.mController.gameObject == null)
        {
            return;
        }
        
        if(__instance.mController.gameObject.TryGetComponent(out CustomPlantBehaviorController customPlantBehavior))
        {
            if (customPlantBehavior.ActivePlantFood is not { HoldsPlant: true })
            {
                customPlantBehavior.PostUpdateShooter();
            }
        }
    }
}