using Il2CppReloaded.Gameplay;
using Il2CppReloaded.Utils;
using MelonLoader;
using PvZReCoreLib.Util;
using UnityEngine;

namespace PvZReCoreLib.Content.Plants;

// Plays one clip of an effect prefab (a projectile's hit effect, a bolt, a zap) ON a zombie: the art is centred on the
// zombie's body, not on its feet origin, and is drawn in the game's particle layer of the zombie's row, so it sits in
// front of the zombie it hits. Counterpart of PlantClipEffect (the same idea for the plant's own skin).
//
// With 'fromWorld' the art is a link between two points instead, as a lightning bolt between a projectile and its
// target: it is rotated to point from 'fromWorld' to the zombie's body centre and stretched along its own width to
// span the whole distance (its height stays as drawn).
//
// 'aimHeight' is where on the zombie the link ends: a fraction of its drawn height (0 feet, 0.5 centre, 1 head top).
//
// With 'followFrom' as well, the link keeps following while its clip plays: every frame its start is moved to what
// 'followFrom' returns (a projectile that keeps flying) and its end to the zombie's body centre (a zombie that walks or is
// knocked back), so a bolt stays joined to both for its whole life instead of hanging where the projectile was when it was
// spawned.
//
// The effect destroys itself when the clip has played. Returns the holder (a Unity null check tells that the clip is
// over), or null when it could not be placed.
public static class ZombieClipEffect
{
    // World units per board pixel at unit board scale (same GameAssembly constant PlantClipEffect uses).
    private const float WorldPerBoardPixel = 2.82f;

    // 'aimHeight' for a beam or bolt that should hit the zombie's body rather than its legs.
    public const float TorsoHeight = 0.7f;

    // The plain hit effect of a projectile: a free-standing copy of the prefab at the zombie's own origin, its
    // Animator playing 'clip' (or its default clip), destroyed after 'lifetime' seconds. Nothing to work out for
    // the caller.
    public static GameObject SpawnHit(Zombie zombie, GameObject prefab, float lifetime, string clip = null, float scale = 1f)
    {
        var controllerObject = zombie?.mController?.gameObject;
        if (controllerObject == null)
        {
            return null;
        }

        return SpawnAtWorld(prefab, controllerObject.transform.position, lifetime, clip, scale);
    }

    // SpawnHit for something that hits again and again (a haunting's pulses): a zombie still showing the last copy
    // gets no new one. Without this, several such plants over a crowd made hundreds of copies a second.
    public static void SpawnHitOnce(Zombie zombie, GameObject prefab, float lifetime, string clip = null)
    {
        var controllerObject = zombie?.mController?.gameObject;
        if (controllerObject == null)
        {
            return;
        }

        var slot = controllerObject.GetComponent<ZombieHitSlot>();
        if (slot == null)
        {
            slot = controllerObject.AddComponent<ZombieHitSlot>();
        }

        if (slot.Current == null)
        {
            slot.Current = SpawnHit(zombie, prefab, lifetime, clip);
        }
    }

    // The same at any world position (e.g. at a projectile).
    public static GameObject SpawnAtWorld(GameObject prefab, Vector3 position, float lifetime, string clip = null, float scale = 1f)
    {
        if (prefab == null)
        {
            return null;
        }

        var instance = UnityEngine.Object.Instantiate(prefab, position, Quaternion.identity);
        if (scale != 1f)
        {
            instance.transform.localScale = Vector3.one * scale;
        }

        if (!string.IsNullOrEmpty(clip))
        {
            UnityUtil.PlayAnimatorState(instance, clip);
        }

        UnityEngine.Object.Destroy(instance, lifetime);
        return instance;
    }

    // A pivot object holding a copy of a prefab with its drawn art centred on the pivot, for a thing the caller moves and spins
    // itself (a thrown or falling shot). 'scale' is the copy's world scale. The caller destroys it.
    public static GameObject CreateCentred(GameObject prefab, float scale, int sortingOrder)
    {
        if (prefab == null)
        {
            return null;
        }

        var pivot = new GameObject("CentredArt");
        var instance = UnityEngine.Object.Instantiate(prefab, pivot.transform, false);
        instance.SetActive(true);
        instance.transform.localPosition = Vector3.zero;
        instance.transform.localScale = new Vector3(scale, scale, 1f);
        foreach (var animator in instance.GetComponentsInChildren<Animator>(true))
        {
            animator.Update(0f);
        }

        var renderers = instance.GetComponentsInChildren<Renderer>(true);
        if (renderers.Length > 0)
        {
            var bounds = renderers[0].bounds;
            if (bounds.size.sqrMagnitude > 0f && bounds.center.sqrMagnitude < 1e10f)
            {
                instance.transform.localPosition = -(bounds.center - instance.transform.position);
            }

            foreach (var renderer in renderers)
            {
                renderer.sortingOrder = sortingOrder;
            }
        }

        return pivot;
    }

    // Puts a link's holder between two points: centred on them, rotated to point from 'from' to 'target', stretched along its
    // own width (its height stays as drawn).
    internal static void Place(Transform holder, Vector3 from, Vector3 target, float artWidth)
    {
        Vector3 delta = target - from;
        float distance = new Vector2(delta.x, delta.y).magnitude;
        float angle = Mathf.Atan2(delta.y, delta.x) * Mathf.Rad2Deg;

        holder.position = (from + target) / 2f;
        holder.rotation = Quaternion.Euler(0f, 0f, angle);
        holder.localScale = new Vector3(Mathf.Max(0.2f, distance / artWidth), 1f, 1f);
    }

    // The centre of everything an object draws (its renderers' combined bounds, in world space).
    public static bool TryGetDrawnCenter(GameObject obj, out Vector3 center)
    {
        return TryGetDrawnPoint(obj, 0.5f, out center);
    }

    // A point inside everything an object draws: the middle of its combined bounds across, and 'heightFraction' of the way up
    // them (0 = the lowest drawn pixel, 0.5 = the centre, 1 = the highest).
    public static bool TryGetDrawnPoint(GameObject obj, float heightFraction, out Vector3 center)
    {
        center = default;
        if (obj == null)
        {
            return false;
        }

        bool any = false;
        Bounds bounds = default;
        foreach (var renderer in obj.GetComponentsInChildren<Renderer>(false))
        {
            if (renderer == null || !renderer.enabled)
            {
                continue;
            }

            // Renderer.bounds is a native call: read it once per renderer (this runs every frame for every live link).
            var rendererBounds = renderer.bounds;
            if (rendererBounds.size.sqrMagnitude <= 0f)
            {
                continue;
            }

            // A renderer that has not been laid out yet can report bounds hundreds of millions of units away (a mesh whose
            // bounds were never computed); it would drag the centre out of the world.
            var c = rendererBounds.center;
            if (!(Mathf.Abs(c.x) < 100000f && Mathf.Abs(c.y) < 100000f && Mathf.Abs(c.z) < 100000f))
            {
                continue;
            }

            if (!any)
            {
                bounds = rendererBounds;
                any = true;
            }
            else
            {
                bounds.Encapsulate(rendererBounds);
            }
        }

        if (any)
        {
            center = bounds.center;
            center.y = bounds.min.y + bounds.size.y * Mathf.Clamp01(heightFraction);
        }

        return any;
    }

    public static GameObject Spawn(Zombie zombie, GameObject prefab, string clip, float fallbackSeconds,
        Vector3? fromWorld = null, float scale = 1f, Func<Vector3?> followFrom = null, float aimHeight = 0.5f, float minLifetime = 0f)
    {
        try
        {
            var controllerObject = zombie?.mController?.gameObject;
            if (prefab == null || controllerObject == null)
            {
                return null;
            }

            float boardScale = controllerObject.transform.parent != null ? controllerObject.transform.parent.lossyScale.x : 1f;
            float world = WorldPerBoardPixel * boardScale;

            // Centre of the zombie's body: where it is actually drawn (its renderers' bounds), which does not depend on
            // how the board's pixels map to the world. Falls back to the rect's centre, relative to the controller.
            Vector3 target;
            if (!TryGetDrawnPoint(controllerObject, aimHeight, out target))
            {
                var rect = zombie.GetZombieRect();
                float centerX = rect.x + rect.width / 2f;
                float centerY = rect.y + rect.height / 2f;
                target = controllerObject.transform.position
                         + new Vector3((centerX - zombie.mPosX) * world, -(centerY - zombie.mPosY) * world, 0f);
            }
            else if (aimHeight != 0.5f)
            {
                // The drawn bounds are not a reliable height scale (a beam aimed at 0.7 of them still landed at the zombie's
                // feet in game), so a height other than the centre comes from the game's own body rect of the zombie, the same
                // rect the plants' shots aim with: aimHeight 0 = feet, 1 = top of the rect (this engine's Y grows downward).
                var bodyRect = zombie.GetZombieRect();
                float bodyY = bodyRect.y + bodyRect.height * (1f - Mathf.Clamp01(aimHeight));
                target.y = controllerObject.transform.position.y - (bodyY - zombie.mPosY) * world;
            }

            var holder = new GameObject("ZombieClipEffect");
            var instance = UnityEngine.Object.Instantiate(prefab, holder.transform, false);
            instance.SetActive(true);
            instance.transform.localPosition = Vector3.zero;
            instance.transform.localScale = Vector3.one * scale;

            // Play the clip and evaluate its first frame NOW, so the art can be measured as it will be drawn: a prefab whose
            // default pose has no sprite yet (the Ultomato beam) measured as empty (width 0), the link was not stretched and
            // the effect was left at the zombie's centre, invisible.
            UnityUtil.PlayAnimatorState(instance, clip);
            foreach (var animator in instance.GetComponentsInChildren<Animator>(true))
            {
                animator.Update(0f);
            }

            // Where the art's own centre is, so the art (not its anchor, which is far below the picture) lands on 'target'.
            var renderers = instance.GetComponentsInChildren<Renderer>(true);
            Vector3 artCenter = instance.transform.position;
            float artWidth = 0f;
            if (renderers.Length > 0)
            {
                var bounds = renderers[0].bounds;
                foreach (var renderer in renderers)
                {
                    bounds.Encapsulate(renderer.bounds);
                }

                artCenter = bounds.center;
                artWidth = bounds.size.x;
            }

            Vector3 offset = artCenter - instance.transform.position;
            instance.transform.localPosition = -offset;

            if (fromWorld.HasValue && artWidth > 0f)
            {
                Place(holder.transform, fromWorld.Value, target, artWidth);

                if (followFrom != null)
                {
                    holder.AddComponent<ClipLink>().Setup(holder.transform, artWidth, fromWorld.Value, target, followFrom, controllerObject, aimHeight);
                }
            }
            else
            {
                holder.transform.position = target;
            }

            // The game's own particle layer for the zombie's row, keeping the pieces' order within the effect.
            int baseOrder = EffectSorting.For(zombie.mRow);
            int lowest = int.MaxValue;
            foreach (var renderer in renderers)
            {
                lowest = Math.Min(lowest, renderer.sortingOrder);
            }

            foreach (var renderer in renderers)
            {
                renderer.sortingOrder = baseOrder + (renderer.sortingOrder - lowest);
            }

            // minLifetime: an effect whose later clips the caller plays itself (the returned holder's first child is the instance,
            // UnityUtil.PlayAnimatorState(instance, clip)) must outlive the first clip.
            float lifetime = Math.Max(minLifetime, UnityUtil.GetAnimatorClipLength(instance, clip, fallbackSeconds));
            UnityEngine.Object.Destroy(holder, lifetime);
            return holder;
        }
        catch (Exception e)
        {
            MelonLogger.Error($"[CoreLib] Zombie clip effect failed: {e}");
            return null;
        }
    }
}

// The hit effect a zombie is showing (ZombieClipEffect.SpawnHitOnce).
[RegisterTypeInIl2Cpp]
public class ZombieHitSlot : MonoBehaviour
{
    public GameObject Current;

    public ZombieHitSlot(IntPtr pointer) : base(pointer)
    {
    }
}

// Keeps a ZombieClipEffect link joined to its two ends while its clip plays (see 'followFrom' on Spawn). A start that can no
// longer be found (the projectile is gone) or a zombie that is gone leaves that end where it last was.
[RegisterTypeInIl2Cpp]
public class ClipLink : MonoBehaviour
{
    private Transform holder;
    private float artWidth;
    private Vector3 from;
    private Vector3 target;
    private Func<Vector3?> followFrom;
    private GameObject targetObject;
    private float aimHeight = 0.5f;

    public ClipLink(IntPtr pointer) : base(pointer)
    {
    }

    public void Setup(Transform holder, float artWidth, Vector3 from, Vector3 target, Func<Vector3?> followFrom, GameObject targetObject, float aimHeight = 0.5f)
    {
        this.aimHeight = aimHeight;
        this.holder = holder;
        this.artWidth = artWidth;
        this.from = from;
        this.target = target;
        this.followFrom = followFrom;
        this.targetObject = targetObject;
    }

    private void Update()
    {
        try
        {
            if (holder == null || followFrom == null)
            {
                return;
            }

            var start = followFrom();
            if (start.HasValue)
            {
                from = start.Value;
            }

            if (targetObject != null && ZombieClipEffect.TryGetDrawnPoint(targetObject, aimHeight, out var center))
            {
                target = center;
            }

            ZombieClipEffect.Place(holder, from, target, artWidth);
        }
        catch (Exception)
        {
            // The projectile or zombie was torn down under the link: it keeps its last place until it ends.
            followFrom = null;
        }
    }
}
