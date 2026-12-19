using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace AreaHarvest;

// Harvests or picks up everything of the same type around the object under the cursor as soon
// as the player presses the pick up key, without requiring any modifier key.
[HarmonyPatch(typeof(Player), nameof(Player.Interact))]
internal static class PlayerInteractPatch
{
    // No layer mask is used when scanning around the player: pickables and dropped items do not
    // all share one layer, and a mask that resolves to the wrong layers harvests nothing without
    // any error. The scans below are a few metres wide and the component lookup filters the hits.

    // A harvested plant throws its items on the ground around itself, so the sweep only has to
    // cover that small area, not the whole harvest radius.
    private const float DropRadius = 2.5f;
    private const float DropSweepInterval = 0.25f;
    private const float DropSweepDuration = 2f;

    // Picks are answered over the network, so the "picked" signal of an object we asked to
    // interact with can arrive a few frames later; after that it no longer belongs to us.
    private const float RequestLifetime = 2f;

    private sealed class HarvestRequest
    {
        // Instance ids of the drops already on the ground when the harvest started: they come
        // from the world or from another player and must never be picked up by this mod.
        public HashSet<int> KnownDrops;
        public float Time;
    }

    private sealed class DropSweep
    {
        public Vector3 Center;
        public string ItemName;
        public HashSet<int> KnownDrops;
        public float Deadline;
    }

    private static readonly Dictionary<int, HarvestRequest> Requests =
        new Dictionary<int, HarvestRequest>();

    private static readonly List<DropSweep> Sweeps = new List<DropSweep>();

    private static bool _collecting;

    private static void Prefix(Player __instance, GameObject go, bool hold, bool alt)
    {
        // Mirrors the guards of Player.Interact so nothing happens when the interaction itself is ignored.
        if (
            !AreaHarvest.Enable.Value
            || hold
            || go == null
            || __instance != Player.m_localPlayer
            || __instance.InAttack()
            || __instance.InDodge()
        )
        {
            return;
        }

        Pickable pickable = go.GetComponentInParent<Pickable>();
        if (pickable != null)
        {
            HarvestSameType(__instance, pickable, alt);
        }
    }

    private static void HarvestSameType(Player player, Pickable hovered, bool alt)
    {
        float radius = AreaHarvest.Radius.Value;
        if (radius <= 0f)
        {
            return;
        }

        string itemName = GetItemName(hovered);
        if (itemName == null)
        {
            return;
        }

        Vector3 center = hovered.transform.position;

        // Take the picture of the drops already on the ground before anything is picked, so the
        // sweep can tell the drops of this harvest from the items dropped by someone else.
        HashSet<int> knownDrops = FindDrops(center, radius + DropRadius);

        ForgetExpiredRequests();

        HarvestRequest request = new HarvestRequest { KnownDrops = knownDrops, Time = Time.time };

        int neighbours = 0;
        HashSet<Pickable> visited = new HashSet<Pickable>();
        foreach (Collider hit in Physics.OverlapSphere(center, radius))
        {
            Pickable pickable = hit.GetComponentInParent<Pickable>();
            if (
                pickable == null
                || !visited.Add(pickable)
                || pickable == hovered
                || !SameType(pickable, itemName)
            )
            {
                continue;
            }

            Remember(request, pickable);
            pickable.Interact(player, false, alt);
            neighbours++;
        }

        // The game interacts with the hovered object right after this prefix, so it is tracked as
        // well: its own drops must be collected too, and only once it has really been picked.
        Remember(request, hovered);

        AreaHarvest.LogDebug(
            $"[diag] harvest {hovered.name} ({itemName}) r={radius} neighbours={neighbours}"
        );
    }

    // Called from the Pickable.SetPicked patch: this pickable has actually been harvested, so its
    // drops can be collected. Anything we did not ask to interact with is ignored, which keeps
    // the harvests of other players out of the mod.
    internal static void OnPicked(Pickable pickable)
    {
        int instanceId = pickable.GetInstanceID();
        AreaHarvest.LogDebug(
            $"[diag] SetPicked {pickable.name} requested={Requests.ContainsKey(instanceId)}"
        );

        if (!Requests.TryGetValue(instanceId, out HarvestRequest request))
        {
            return;
        }

        Requests.Remove(instanceId);

        string itemName = GetItemName(pickable);
        if (Time.time - request.Time > RequestLifetime || itemName == null)
        {
            return;
        }

        Sweeps.Add(
            new DropSweep
            {
                Center = pickable.transform.position,
                ItemName = itemName,
                KnownDrops = request.KnownDrops,
                Deadline = Time.time + DropSweepDuration,
            }
        );

        if (!_collecting && AreaHarvest.Instance != null)
        {
            _collecting = true;
            AreaHarvest.Instance.StartCoroutine(CollectDrops());
        }
    }

    internal static void Reset()
    {
        Requests.Clear();
        Sweeps.Clear();
        _collecting = false;
    }

    private static bool SameType(Pickable pickable, string itemName)
    {
        return GetItemName(pickable) == itemName;
    }

    // SharedData is a plain [Serializable] class carried by each item prefab, so Instantiate gives
    // every dropped item its own copy of it: two drops of the same item never share the instance,
    // and comparing references never matches. The name of the shared data is the localization key
    // of the item type, which is what actually identifies it.
    private static string GetItemName(Pickable pickable)
    {
        if (pickable.m_itemPrefab == null)
        {
            return null;
        }

        ItemDrop prefab = pickable.m_itemPrefab.GetComponent<ItemDrop>();
        return prefab == null ? null : prefab.m_itemData.m_shared.m_name;
    }

    private static void Remember(HarvestRequest request, Pickable pickable)
    {
        Requests[pickable.GetInstanceID()] = request;
    }

    private static void ForgetExpiredRequests()
    {
        List<int> expired = null;
        foreach (KeyValuePair<int, HarvestRequest> entry in Requests)
        {
            if (Time.time - entry.Value.Time <= RequestLifetime)
            {
                continue;
            }

            expired ??= new List<int>();
            expired.Add(entry.Key);
        }

        if (expired == null)
        {
            return;
        }

        foreach (int instanceId in expired)
        {
            Requests.Remove(instanceId);
        }
    }

    private static HashSet<int> FindDrops(Vector3 center, float radius)
    {
        HashSet<int> drops = new HashSet<int>();
        foreach (Collider hit in Physics.OverlapSphere(center, radius))
        {
            Rigidbody body = hit.attachedRigidbody;
            if (body == null)
            {
                continue;
            }

            ItemDrop drop = body.GetComponent<ItemDrop>();
            if (drop != null)
            {
                drops.Add(drop.GetInstanceID());
            }
        }

        return drops;
    }

    private static IEnumerator CollectDrops()
    {
        while (Sweeps.Count > 0)
        {
            float now = Time.time;
            for (int i = Sweeps.Count - 1; i >= 0; i--)
            {
                DropSweep sweep = Sweeps[i];
                if (now > sweep.Deadline)
                {
                    Sweeps.RemoveAt(i);
                    continue;
                }

                PickUpDrops(sweep);
            }

            yield return new WaitForSeconds(DropSweepInterval);
        }

        _collecting = false;
    }

    private static void PickUpDrops(DropSweep sweep)
    {
        Player player = Player.m_localPlayer;
        if (player == null)
        {
            return;
        }

        Inventory inventory = player.GetInventory();
        HashSet<ItemDrop> visited = new HashSet<ItemDrop>();
        int found = 0;
        int picked = 0;
        foreach (Collider hit in Physics.OverlapSphere(sweep.Center, DropRadius))
        {
            Rigidbody body = hit.attachedRigidbody;
            if (body == null)
            {
                continue;
            }

            ItemDrop drop = body.GetComponent<ItemDrop>();
            if (drop == null || !visited.Add(drop))
            {
                continue;
            }

            found++;

            // Read the real stack from the network data and skip items that would not fit, so a
            // full inventory does not spam the "no room" message for every item in the radius.
            drop.Load();
            if (drop.m_itemData.m_shared.m_name != sweep.ItemName)
            {
                AreaHarvest.LogDebug($"[diag] skip type {drop.m_itemData.m_shared.m_name}");
                continue;
            }

            if (sweep.KnownDrops.Contains(drop.GetInstanceID()))
            {
                continue;
            }

            if (!inventory.CanAddItem(drop.m_itemData))
            {
                AreaHarvest.LogDebug("[diag] skip no room");
                continue;
            }

            AreaHarvest.LogDebug(
                $"[diag] pick {drop.m_itemData.m_shared.m_name} x{drop.m_itemData.m_stack} canPick={drop.CanPickup()} dist={Vector3.Distance(drop.transform.position, player.transform.position):F2}"
            );
            drop.Pickup(player);
            picked++;
        }

        AreaHarvest.LogDebug(
            $"[diag] sweep found={found} picked={picked} remaining={Sweeps.Count}"
        );
    }
}

// Pickable.SetPicked is the reliable "this object has really been harvested" signal: it is set
// by the owner of the object (or synced from it) once the pick went through, unlike the return
// value of Interact which says nothing about the outcome.
[HarmonyPatch(typeof(Pickable), nameof(Pickable.SetPicked))]
internal static class PickableSetPickedPatch
{
    private static void Prefix(Pickable __instance, bool picked)
    {
        if (!picked || !AreaHarvest.Enable.Value)
        {
            return;
        }

        PlayerInteractPatch.OnPicked(__instance);
    }
}
