using Il2CppReloaded.Gameplay;
using MelonLoader;
using PvZReCoreLib.Content.Plants.Behavior;
using UnityEngine;

namespace PvZReCoreLib.Content.Plants;

// Plant Food, opt-in per plant: planting a plant on top of itself (same seed, normal sun cost and recharge) feeds the plant that is
// already there.
//
// A feature registers one effect factory for its plant's behaviour controller class:
//
//     PlantFood.Register("MyBehaviorController", () => new MyPlantFood());
//
// The registration is by class name so that a mod can give Plant Food to a plant another mod owns. Planting is handled by PlantTiles like any
// other planting of a plant on itself: CanPlantAt turns "tile occupied" into Ok, and the new plant hands the food over on its
// first update tick and removes itself. So it works with mouse and controller and for either player.
//
// While an effect runs, the plant's own behaviour is held (no native shooting, no PostPlantUpdate) and its ExecuteAttack Animation
// Events go to the effect. All state lives on the plant's controller; the only static data is the table of registered effects.
//
// Nuts (CustomPlantDefinition.m_healsOnReplant): a damaged one is only healed, as before; a healthy one is fed.
public static class PlantFood
{
    private static readonly Dictionary<string, Func<PlantFoodEffect>> Effects = new();
    private static readonly Dictionary<string, Func<CustomPlantBehaviorController, bool>> Resumes = new();

    // 'resume': for a lasting effect (armour) whose state is kept in the plant itself. Asked once on the first update tick of a
    // plant (also one restored from a save); true = the effect is started again with Resumed set.
    public static void Register(string controllerTypeName, Func<PlantFoodEffect> factory,
        Func<CustomPlantBehaviorController, bool> resume = null)
    {
        Effects[controllerTypeName] = factory;
        if (resume != null)
        {
            Resumes[controllerTypeName] = resume;
        }
    }

    internal static void TryResume(CustomPlantBehaviorController controller)
    {
        try
        {
            if (Resumes.TryGetValue(controller.GetType().Name, out var resume) && resume(controller))
            {
                Start(controller, true);
            }
        }
        catch (Exception e)
        {
            MelonLogger.Error($"[CoreLib] Plant Food resume failed: {e}");
        }
    }

    // Once for each planted plant: loads what its Plant Food will draw, so the first feed does not stall on the disk.
    internal static void Preload(CustomPlantBehaviorController controller)
    {
        try
        {
            if (Effects.TryGetValue(controller.GetType().Name, out var factory))
            {
                factory().Preload();
            }
        }
        catch (Exception e)
        {
            MelonLogger.Warning($"[CoreLib] Plant Food preload failed ({controller.GetType().Name}): {e.Message}");
        }
    }

    // True when planting this plant on itself would feed it now.
    public static bool CanFeed(CustomPlantBehaviorController controller)
    {
        return controller != null && controller.ActivePlantFood is not { HoldsPlant: true }
               && Effects.ContainsKey(controller.GetType().Name);
    }

    // Feeds a plant directly. False when its class has no registered effect or a burst is already running. A lasting effect
    // that does not hold the plant (armour) is replaced by the new one.
    public static bool Start(CustomPlantBehaviorController controller, bool resumed = false)
    {
        if (controller == null || controller.ActivePlantFood is { HoldsPlant: true }
            || !Effects.TryGetValue(controller.GetType().Name, out var factory))
        {
            return false;
        }

        Stop(controller);
        var effect = factory();
        effect.Resumed = resumed;
        effect.Owner = controller;
        controller.ActivePlantFood = effect;
        try
        {
            effect.Begin();
        }
        catch (Exception e)
        {
            MelonLogger.Error($"[CoreLib] Plant Food start failed ({controller.GetType().Name}): {e}");
            Stop(controller);
        }

        return true;
    }

    // One plant tick of the running effect (called from the shared Plant.Update patch).
    internal static void Tick(CustomPlantBehaviorController controller)
    {
        var effect = controller.ActivePlantFood;
        try
        {
            effect.Ticks++;
            effect.Overlay?.Sync();
            if (!effect.Update())
            {
                Stop(controller);
            }
        }
        catch (Exception e)
        {
            MelonLogger.Error($"[CoreLib] Plant Food failed ({controller.GetType().Name}): {e}");
            Stop(controller);
        }
    }

    public static void Stop(CustomPlantBehaviorController controller)
    {
        var effect = controller.ActivePlantFood;
        if (effect == null)
        {
            return;
        }

        controller.ActivePlantFood = null;
        try
        {
            effect.Overlay?.Dispose();
            effect.Overlay = null;
            effect.End();
        }
        catch (Exception e)
        {
            MelonLogger.Error($"[CoreLib] Plant Food end failed ({controller.GetType().Name}): {e}");
        }
    }
}

// One running Plant Food burst of one plant. Derive, and register with PlantFood.Register.
public abstract class PlantFoodEffect
{
    public CustomPlantBehaviorController Owner { get; internal set; }
    public Plant Plant => Owner.Plant;
    public Board Board => Owner.Board;

    // False for a lasting effect (armour) that only adds to the plant: the plant keeps shooting, updating and hearing its own
    // attack events, and can be fed again.
    public virtual bool HoldsPlant => true;

    // True for what belongs to the plant for good (armour): it stays when a round is over. A burst is stopped.
    public virtual bool OutlastsPlay => false;

    // Started again for a plant whose state says it still has the effect (see PlantFood.Register).
    public bool Resumed { get; internal set; }

    // Asked before the plant is squished: true when the effect takes the hit instead.
    public virtual bool TryAbsorbSquish()
    {
        return false;
    }

    // Plant ticks since the start (about 100 a second, follows the game speed).
    public int Ticks { get; internal set; }

    // The burst's own art, drawn in place of the plant's skin. Removed automatically when the effect ends.
    public PlantSkinOverlay Overlay;

    // Loads the effect's art ahead of its first use (called on an effect that is then thrown away).
    public virtual void Preload()
    {
    }

    public virtual void Begin()
    {
    }

    // Once per plant tick. Return false when the burst is over.
    public abstract bool Update();

    // An ExecuteAttack Animation Event of the overlay's clip.
    public virtual void OnAttackEvent()
    {
    }

    public virtual void End()
    {
    }
}

// A second animated skin drawn exactly where the plant's own skin is, while the plant's own skin is hidden and paused. For art the
// plant's own prefab does not have (Plant Food clips, an upgraded look): the prefab has the same shape as a skin prefab (an "anim"
// child with SpriteRenderer, Animator, AudioSource), so its baked PlaySound / ExecuteAttack events work as on the plant.
// The owner calls Sync once per tick (effects do not have to: PlantFood does it) and Dispose to get the normal skin back.
public sealed class PlantSkinOverlay
{
    private GameObject holder;
    private Animator animator;
    private SpriteRenderer renderer;
    private SpriteRenderer realRenderer;
    private Animator realAnimator;

    public bool IsAlive => holder != null;

    // 'keepPlantRunning': the plant's own skin is only hidden, its Animator (and attack events) carry on.
    public static PlantSkinOverlay Create(CustomPlantBehaviorController owner, GameObject prefab, string state = null,
        bool keepPlantRunning = false)
    {
        try
        {
            var controllerObject = owner?.Plant?.mController?.gameObject;
            var realAnim = FindSkinAnim(owner?.Plant);
            if (prefab == null || controllerObject == null || realAnim == null)
            {
                return null;
            }

            var holder = new GameObject("PlantSkinOverlay");
            holder.transform.SetParent(controllerObject.transform, false);

            var instance = UnityEngine.Object.Instantiate(prefab, holder.transform, false);
            instance.SetActive(true);
            instance.transform.localScale = Vector3.one;

            var anim = instance.transform.Find("anim");
            if (anim == null)
            {
                UnityEngine.Object.Destroy(holder);
                return null;
            }

            float factor = anim.lossyScale.x != 0f ? realAnim.lossyScale.x / anim.lossyScale.x : 1f;
            instance.transform.localScale = new Vector3(factor, factor, factor);
            instance.transform.position += realAnim.position - anim.position;
            anim.gameObject.AddComponent<Common.Audio.AnimationScripts>();

            var overlay = new PlantSkinOverlay
            {
                holder = holder,
                animator = anim.GetComponent<Animator>(),
                renderer = anim.GetComponent<SpriteRenderer>(),
                realRenderer = realAnim.GetComponent<SpriteRenderer>(),
                realAnimator = keepPlantRunning ? null : realAnim.GetComponent<Animator>(),
            };

            if (!string.IsNullOrEmpty(state))
            {
                overlay.Play(state);
            }

            if (overlay.realAnimator != null)
            {
                overlay.realAnimator.enabled = false;
            }

            overlay.Sync();
            return overlay;
        }
        catch (Exception e)
        {
            MelonLogger.Error($"[CoreLib] Plant skin overlay failed: {e}");
            return null;
        }
    }

    public void Play(string state)
    {
        if (animator != null)
        {
            animator.Play(state, 0, 0f);
        }
    }

    public bool IsPlaying(string state)
    {
        return animator != null && animator.GetCurrentAnimatorStateInfo(0).IsName(state);
    }

    // True once 'state' is the current one and has played to its end.
    public bool IsFinished(string state)
    {
        if (animator == null)
        {
            return true;
        }

        var info = animator.GetCurrentAnimatorStateInfo(0);
        return info.IsName(state) && info.normalizedTime >= 0.99f;
    }

    // Keeps the plant's own skin hidden and copies its tint and draw order to the overlay.
    public void Sync()
    {
        if (holder == null || renderer == null || realRenderer == null)
        {
            return;
        }

        realRenderer.enabled = false;
        renderer.color = realRenderer.color;
        renderer.sharedMaterial = realRenderer.sharedMaterial;
        renderer.sortingLayerID = realRenderer.sortingLayerID;
        renderer.sortingOrder = realRenderer.sortingOrder;
    }

    public void Dispose()
    {
        if (holder != null)
        {
            UnityEngine.Object.Destroy(holder);
            holder = null;
        }

        if (realRenderer != null)
        {
            realRenderer.enabled = true;
        }

        if (realAnimator != null)
        {
            // Re-enabling restarts the Animator in its default state (idle).
            realAnimator.enabled = true;
        }
    }

    private static Transform FindSkinAnim(Plant plant)
    {
        var controller = plant?.mController;
        if (controller == null)
        {
            return null;
        }

        var anim = controller.AnimationController?.gameObject.transform.Find("SpriteRendererSkin/anim");
        if (anim != null)
        {
            return anim;
        }

        foreach (var child in controller.gameObject.GetComponentsInChildren<Transform>(true))
        {
            if (child.name == "anim" && child.parent != null && child.parent.name == "SpriteRendererSkin")
            {
                return child;
            }
        }

        return null;
    }
}
