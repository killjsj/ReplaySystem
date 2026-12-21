using System;
using System.Linq;
using InventorySystem;
using InventorySystem.Items;
using InventorySystem.Items.Pickups;
using LabApi.Events.Arguments.PlayerEvents;
using LabApi.Events.Handlers;
using LabApi.Features.Wrappers;
using PlayerRoles.FirstPersonControl;
using ReplaySystem;
using UnityEngine;

public sealed partial class ServerReplayTest
{
    readonly Dummy[] users = new Dummy[4];
    readonly Vector3[] aim = new Vector3[4];
    InteractableToy press, blocked;
    Door testDoor, anchoredDoor;
    Pickup sourcePickup;
    int presses, rejected, sourced;

    void CheckSource(ReferenceHub hub, ItemBase item, ItemPickupBase source)
    {
        if (source == sourcePickup.Base && item.ItemSerial != sourcePickup.Serial) sourced++;
    }

    void ContactTest(float elapsed)
    {
        if (ServerStatic.ServerPort != 17787) throw new Exception("Test server only");
        if (phase != 0 && elapsed > 15) throw new Exception("Contact timeout");
        switch (phase)
        {
            case 0:
                Round.IsLobbyLocked = true;
                var floor = new GameObject("Interaction test").AddComponent<BoxCollider>();
                floor.transform.position = origin + Vector3.down * 1.5f;
                floor.size = new Vector3(70, 1, 12);
                for (int i = 0; i < users.Length; ++i) users[i] = MakeTarget(origin + Vector3.right * i * 7);
                Next(1);
                break;
            case 1 when elapsed > .8:
                for (int i = 0; i < users.Length; ++i)
                {
                    users[i].Position = origin + Vector3.right * i * 7;
                    var look = ((IFpcRole)users[i].RoleBase).FpcModule.MouseLook;
                    look.CurrentHorizontal = 0;
                    look.CurrentVertical = 0;
                    look.UpdateRotation();
                    var cam = users[i].ReferenceHub.PlayerCameraReference;
                    aim[i] = cam.position + cam.forward * 1.7f;
                }
                press = InteractableToy.Create(aim[0] + Vector3.right);
                blocked = InteractableToy.Create(aim[1] + Vector3.right);
                sourcePickup = Pickup.Create(ItemType.Medkit, aim[2] + Vector3.right);
                sourcePickup.Rigidbody.isKinematic = true;
                var doors = Door.List.Where(d => !d.IsDestroyed && !d.IsPrefab && !d.IsLocked &&
                    d.CanInteract && !d.IsOpened && (int)d.Permissions == 0 && d.Base.netIdentity.sceneId == 0).Take(2).ToArray();
                testDoor = doors[0];
                anchoredDoor = doors[1];
                Run("record " + label);
                Next(2);
                break;
            case 2 when elapsed > 1.1:
                press.Base.ServerInteract(users[0].ReferenceHub, 0);
                blocked.Base.ServerInteract(users[1].ReferenceHub, 0);
                users[2].AddItem(sourcePickup);
                sourcePickup.Destroy();
                anchoredDoor.IsOpened = true;
                PlayerEvents.OnInteractedDoor(new PlayerInteractedDoorEventArgs(users[3].ReferenceHub, anchoredDoor.Base, true));
                testDoor.IsOpened = true;
                PlayerEvents.OnInteractedDoor(new PlayerInteractedDoorEventArgs(users[3].ReferenceHub, testDoor.Base, true));
                Next(3);
                break;
            case 3 when elapsed > 2.5:
                Run("stop record");
                foreach (var user in users) user.Despawn();
                press.Position = aim[0];
                blocked.Position = aim[1];
                var wall = new GameObject("Occluder").AddComponent<BoxCollider>();
                wall.transform.position = aim[1] - Vector3.forward * .85f;
                wall.size = new Vector3(1, 2, .15f);
                press.Base.OnInteracted += hub => presses++;
                blocked.Base.OnInteracted += hub => rejected++;
                sourcePickup = Pickup.Create(ItemType.Medkit, aim[2]);
                sourcePickup.Rigidbody.isKinematic = true;
                sourcePickup.IsLocked = false;
                InventoryExtensions.OnItemAdded += CheckSource;
                anchoredDoor.IsOpened = false;
                testDoor.IsOpened = false;
                testDoor.Transform.SetPositionAndRotation(aim[3] - Vector3.up * 1.4f, Quaternion.identity);
                Next(4);
                break;
            case 4 when elapsed > 1:
                animation = ReplayApi.StartAnimation(label, toyMode: ToyPlaybackMode.ReuseExisting);
                Next(5);
                break;
            case 5 when PlaybackMilliseconds() > 2200:
                var status = Run("status");
                Log($"Interaction results toy={presses} blocked={rejected} pickup={sourced} door={testDoor.IsOpened} anchored={anchoredDoor.IsOpened}");
                if (presses != 1 || rejected != 0 || sourced != 1 || !testDoor.IsOpened || !anchoredDoor.IsOpened ||
                    !status.Contains("rayMatches=3 ") || sourcePickup.IsDestroyed || sourcePickup.IsLocked)
                    throw new Exception("Wrong contact");
                ReplayApi.Stop(animation);
                InventoryExtensions.OnItemAdded -= CheckSource;
                if (testDoor.IsOpened || anchoredDoor.IsOpened) throw new Exception("Door not restored");
                Log("PASS contact reuse by ray with occlusion");
                Disable();
                Application.Quit();
                break;
        }
    }
}
