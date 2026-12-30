using Il2CppReloaded.Characters;
using Il2CppSource.Controllers;
using MelonLoader;
using PvZReCoreLib.Content.Common.Audio;
using PvZReCoreLib.Content.Plants;
using PvZReCoreLib.Util;
using UnityEngine;

namespace PvZReCoreLib.Content.Common.Skins.SkinDataTypes;

public abstract class SpriteRendererSkin : SkinType
{
    #region Variables

    public string AssetBundleId;
    public string SkinPrefabId;

    public Vector3 ScaleOverride = Vector3.one;

    #endregion

    #region Constructors



    #endregion

    #region Methods

    public override void ApplySkin(GameObject obj)
    {
        Action<GameObject> onSkinLoaded = (skinGameObject) =>
        {
            // TODO maybe GC errors?
            var instance = UnityEngine.Object.Instantiate(skinGameObject, obj.transform, false);
            instance.SetName("SpriteRendererSkin");

            // Defensive - ensures the skin is visible even if a future prefab/bundle change ever
            // saves it inactive; harmless no-op for already-active skins.
            instance.SetActive(true);

            instance.transform.Find("anim").gameObject.AddComponent<AnimationScripts>();
            ApplyScale(instance.transform);

            // ReloadedController.InitSorting() only scans for Renderer components once, at Awake -
            // well before this async asset-bundle load finishes and the skin's own renderers exist.
            // Those renderers never get registered with the game's depth-sorting system as a result,
            // so they render at Unity's default sortingOrder/layer - which sits above fog and other
            // properly-managed layers. Re-running InitSorting() now that the renderers actually
            // exist fixes that; plants don't move once placed, so a one-time re-scan is sufficient.
            ReloadedController reloadedController = obj.GetComponent<ReloadedController>();
            if (reloadedController == null && obj.transform.parent != null)
            {
                reloadedController = obj.transform.parent.GetComponent<ReloadedController>();
            }

            if (reloadedController != null)
            {
                reloadedController.InitSorting();
            }
            else
            {
                MelonLogger.Warning($"[CoreLib] SpriteRendererSkin.ApplySkin: could not find a ReloadedController on '{obj.name}' or its parent to refresh sorting - custom skin sprites may render on the wrong layer.");
            }
        };
        RegistryBridge.LoadAssetFromAssetBundle<GameObject>(AssetBundleId, SkinPrefabId, onSkinLoaded);
    }

    protected virtual void ApplyScale(Transform skin)
    {
        skin.localScale = ScaleOverride;
    }

    // Resizes a skin about the middle of its drawn art, so the size never moves it. Shot art carries its height in an anchor far
    // below the picture; scaled about that anchor, a bigger shot also flew higher.
    public static void ScaleAboutArt(Transform skin, Vector3 scale)
    {
        if (skin.localScale == scale)
        {
            return;
        }

        var found = TryGetArtBounds(skin, out var before);
        skin.localScale = scale;

        if (found)
        {
            CentreArtOn(skin, before.center);
        }
        else
        {
            MelonLogger.Warning($"[CoreLib] '{skin.parent?.name}': no picture to centre on, scaled about its anchor");
        }
    }

    // Where an object's picture is drawn. False when it has none.
    public static bool TryGetArtBounds(Transform obj, out Bounds bounds)
    {
        var renderer = obj.GetComponentInChildren<SpriteRenderer>(true);
        if (renderer != null && renderer.sprite == null)
        {
            // A prefab has no picture until its animation's first frame.
            foreach (var animator in obj.GetComponentsInChildren<Animator>(true))
            {
                animator.Update(0f);
            }
        }

        bounds = renderer != null ? renderer.bounds : default;
        return bounds.size.sqrMagnitude > 0f && bounds.center.sqrMagnitude < 1e10f;
    }

    // Moves an object so the middle of its picture is on 'point' (world), wherever its anchor is.
    public static void CentreArtOn(Transform obj, Vector3 point)
    {
        if (TryGetArtBounds(obj, out var bounds))
        {
            obj.position += point - bounds.center;
        }
    }

    public override void CleanUpSkin(GameObject obj)
    {
        var existingChild = obj.transform.Find("SpriteRendererSkin");
        if (existingChild != null && existingChild.gameObject != null)
        {
            // Destroy only takes effect at the end of the frame, and the next skin re-runs
            // InitSorting before then. Detach first, or the game's draw-order list keeps the dying
            // renderer and Renderer.set_sortingOrder throws on every Update afterwards (seen on
            // reused projectiles).
            existingChild.gameObject.SetActive(false);
            existingChild.SetParent(null, false);
            UnityEngine.Object.Destroy(existingChild.gameObject);
        }
    }

    public override void PlayAnimation(
        GameObject obj,
        string animationName, CharacterTracks track, float fps, AnimLoopType loopType)
    {
        var existingChild = obj.transform.Find("SpriteRendererSkin/anim");
        if (existingChild == null || existingChild.gameObject == null)
        {
            return;
        }

        var spriteAnimator = existingChild.GetComponent<Animator>();
        if (spriteAnimator == null)
        {
            return;
        }

        if(spriteAnimator.GetCurrentStateName(0) == animationName)
        {
            return;
        }
        spriteAnimator.Play(animationName);
    }

    #endregion
}
