using System;
using System.Collections.Generic;
using AdminToys;
using Interactables;
using Interactables.Interobjects.DoorUtils;
using InventorySystem.Items;
using InventorySystem.Items.Pickups;
using LabApi.Events.Arguments.PlayerEvents;
using LabApi.Features.Wrappers;
using Mirror;
using PlayerRoles.FirstPersonControl;
using UnityEngine;

namespace ReplaySystem
{
    internal sealed class ContactTrack
    {
        enum Kind : byte { Open, Close, Press, Search, Pickup }
        const float Reach = 3f;
        int rays, reused;
        public ReplayArea Area;
        public string Stats => $"rayMatches={rays} contacts={reused}";

        static void Record(ReferenceHub actor, NetworkIdentity id, Kind kind)
        {
            var w = Director.Actions?.Contacts;
            if (w == null || actor == null || id == null || id.netId == 0 ||
                Director.RecordingArea?.Contains(actor) == false || Director.RecordingArea?.Contains(id.transform.position) == false) return;
            w.WriteByte((byte)kind);
            w.WriteUInt(actor.netId);
            new ObjectKey(id).Write(w);
            w.WriteUInt(id.assetId);
        }

        public static void DoorUsed(PlayerInteractedDoorEventArgs ev)
        {
            if (ev.CanOpen) Record(ev.Player.ReferenceHub, ev.Door.Base.netIdentity,
                ev.Door.IsOpened ? Kind.Open : Kind.Close);
        }

        public static void ToyUsed(PlayerInteractedToyEventArgs ev) =>
            Record(ev.Player.ReferenceHub, ev.Interactable.Base.netIdentity, Kind.Press);

        public static void ToySearched(PlayerSearchedToyEventArgs ev) =>
            Record(ev.Player.ReferenceHub, ev.Interactable.Base.netIdentity, Kind.Search);

        public static void PickedUp(ReferenceHub hub, ItemBase item, ItemPickupBase pickup)
        {
            var w = Director.Actions?.Contacts;
            if (w == null || pickup == null || item == null || hub == null || pickup.netId == 0 ||
                Director.RecordingArea?.Contains(hub) == false || Director.RecordingArea?.Contains(pickup.transform.position) == false ||
                item.ServerAddReason != ItemAddReason.PickedUp) return;
            Record(hub, pickup.netIdentity, Kind.Pickup);
            w.WriteUShort(item.ItemSerial);
            w.WriteInt((int)item.ItemTypeId);
            w.WriteVector3(pickup.transform.position);
        }

        // The replay never accepts a target netId from the current session by number.
        // Raycast only at a recorded action, ignoring the shooter's own colliders.
        static NetworkIdentity Trace(Dummy actor, out byte button)
        {
            button = 0;
            if (!(actor.RoleBase is IFpcRole role) || !role.FpcModule.ModuleReady) return null;
            role.FpcModule.MouseLook.UpdateRotation();
            var cam = actor.ReferenceHub.PlayerCameraReference;
            Physics.SyncTransforms();
            var hits = Physics.RaycastAll(cam.position, cam.forward, Reach, Physics.DefaultRaycastLayers,
                QueryTriggerInteraction.Collide);
            Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
            foreach (var hit in hits)
            {
                var c = hit.collider;
                if (c.GetComponentInParent<ReferenceHub>() == actor.ReferenceHub) continue;
                if (c.TryGetComponent<InteractableCollider>(out var control) && control.Target is NetworkBehaviour target)
                {
                    button = control.ColliderId;
                    return target.netIdentity;
                }
                var id = c.GetComponentInParent<NetworkIdentity>();
                if (id != null && (id.TryGetComponent<ItemPickupBase>(out _) ||
                    id.TryGetComponent<DoorVariant>(out _) || id.TryGetComponent<InvisibleInteractableToy>(out _))) return id;
                if (!c.isTrigger) return null;
            }
            return null;
        }

        static NetworkIdentity FindPickup(Vector3 position, ItemType type)
        {
            NetworkIdentity result = null;
            foreach (var p in Pickup.List)
            {
                if (!ItemStage.Available(p) || p.Type != type || (p.Position - position).sqrMagnitude > .0004f) continue;
                if (result != null) return null;
                result = p.NetworkIdentity;
            }
            return result;
        }

        static NetworkIdentity FindDoor(ObjectKey key)
        {
            var anchor = key.StableAnchor;
            if (anchor == null) return null;
            NetworkIdentity result = null;
            foreach (var door in Door.List)
            {
                if (door.IsDestroyed || door.IsPrefab) continue;
                var id = door.Base.netIdentity;
                if (new ObjectKey(id).StableAnchor != anchor) continue;
                if (result != null) return null;
                result = id;
            }
            return result;
        }

        public void Play(ItemFrame frame, Dictionary<uint, Dummy> cast, WorldStage world, ItemStage items,
            Dictionary<Door, bool> changed, RpcTrack track)
        {
            if (frame.Contacts.Count == 0) return;
            using var r = NetworkReaderPool.Get(frame.Contacts);
            while (r.Remaining != 0)
            {
                var kind = (Kind)r.ReadByte();
                uint owner = r.ReadUInt();
                var key = new ObjectKey(r);
                r.ReadUInt(); // Original build asset ID, retained for ITM9 readers.
                ushort serial = kind == Kind.Pickup ? r.ReadUShort() : (ushort)0;
                var type = kind == Kind.Pickup ? (ItemType)r.ReadInt() : ItemType.None;
                var position = kind == Kind.Pickup ? r.ReadVector3() : default;
                if (!cast.TryGetValue(owner, out var actor) || actor.IsDestroyed || !actor.IsAlive) continue;
                bool door = kind == Kind.Open || kind == Kind.Close;
                NetworkIdentity id = door ? FindDoor(key) : kind == Kind.Pickup
                    ? FindPickup(position, type) : world.Existing(key.Recorded);
                byte button = 0;
                bool ray = id == null;
                if (ray) id = Trace(actor, out button);
                if (id == null || id.netId == 0 || Area?.Contains(id.transform.position) == false || id.visible == Visibility.ForceHidden) continue;
                if (kind == Kind.Pickup)
                {
                    if (!frame.Inventory.TryGetValue(serial, out var entry) || entry.Owner != owner || entry.Type != type ||
                        !id.TryGetComponent<ItemPickupBase>(out var source) || source.Info.ItemId != type ||
                        !items.UsePickup(serial, Pickup.Get(source))) continue;
                }
                else if (door)
                {
                    if (!id.TryGetComponent<DoorVariant>(out var dv)) continue;
                    var live = Door.Get(dv);
                    if (live == null || live.IsOpened == (kind == Kind.Open)) continue;
                    if (!changed.ContainsKey(live)) changed.Add(live, live.IsOpened);
                    dv.ServerInteract(actor.ReferenceHub, button);
                    if (live.IsOpened != (kind == Kind.Open)) continue;
                }
                else
                {
                    if (kind != Kind.Press && kind != Kind.Search ||
                        !id.TryGetComponent<InvisibleInteractableToy>(out var toy) || toy.IsLocked ||
                        ray && !world.AdoptToy(key.Recorded, id)) continue;
                    if (kind == Kind.Press) toy.ServerInteract(actor.ReferenceHub, button);
                    else
                    {
                        var search = new InvisibleInteractableToy.InteractableToySearchCompletor(actor.ReferenceHub, toy, Reach * Reach);
                        if (!search.ValidateStart()) continue;
                        search.Complete();
                    }
                }
                if (ray) rays++;
                reused++;
                track.Mapping(key.Recorded, id.netId, ray ? "Raycast" : "Contact");
            }
        }
    }
}
