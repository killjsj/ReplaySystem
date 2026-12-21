using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using AdminToys;
using InventorySystem.Items.Identifiers;
using InventorySystem.Items.Pickups;
using Mirror;
using UnityEngine;
using Logger = LabApi.Features.Console.Logger;

namespace ReplaySystem
{
    // Review-only state. This never invokes a gameplay property setter, a hook or OnSerialize.
    internal sealed class SyncCapture
    {
        sealed class Field
        {
            public ushort Id;
            public string Owner, Name, Type;
            public Func<NetworkBehaviour, object> Read;
        }

        sealed class Entity
        {
            public readonly Dictionary<int, byte[]> Values = new();
            public int Seen;
        }

        readonly Dictionary<Type, Field[]> layouts = new();
        readonly Dictionary<uint, Entity> entities = new();
        readonly List<uint> removed = new();
        readonly List<(byte Kind, uint Id)> links = new();
        readonly HashSet<ushort> warned = new();
        readonly NetworkWriter changes = new(), encoded = new();
        ushort nextField;
        int tick;

        static string TypeName(Type type)
        {
            if (!type.IsGenericType) return type.Name;
            return type.Name.Split('`')[0] + "<" +
                string.Join(", ", type.GetGenericArguments().Select(TypeName)) + ">";
        }

        Field[] Layout(Type type)
        {
            if (layouts.TryGetValue(type, out var known)) return known;
            var list = new List<Field>();
            void Add(Type owner, string name, string fieldType, Func<NetworkBehaviour, object> read)
            {
                var field = new Field { Id = checked(++nextField), Owner = owner.FullName, Name = name,
                    Type = fieldType, Read = read };
                list.Add(field);
                changes.WriteByte(2);
                changes.WriteUShort(field.Id);
                changes.WriteString(type.FullName);
                changes.WriteString(field.Owner);
                changes.WriteString(name);
                changes.WriteString(fieldType);
            }

            // Private inherited fields are omitted by a single GetFields on the derived type.
            for (Type t = type; t != null && t != typeof(NetworkBehaviour); t = t.BaseType)
            {
                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.NonPublic |
                    BindingFlags.Public | BindingFlags.DeclaredOnly))
                {
                    if (!f.IsDefined(typeof(SyncVarAttribute), false) &&
                        !typeof(SyncObject).IsAssignableFrom(f.FieldType)) continue;
                    Add(t, f.Name, TypeName(f.FieldType), f.GetValue);
                }
            }
            if (type == typeof(ReferenceHub))
            {
                Add(type, "PlayerId", "Int32", b => ((ReferenceHub)b).PlayerId);
                Add(type, "Mode", nameof(CentralAuth.ClientInstanceMode), b => ((ReferenceHub)b).Mode);
                Add(type, "IsDummy", "Boolean", b => ((ReferenceHub)b).IsDummy);
                Add(type, "networkIdentity.assetId", "UInt32", b => b.netIdentity.assetId);
                Add(type, "networkIdentity.sceneId", "UInt64", b => b.netIdentity.sceneId);
                Add(type, "networkIdentity.visible", nameof(Visibility), b => b.netIdentity.visible);
                // Record the hub wiring, without traversing arbitrary component internals.
                foreach (var component in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
                    if (typeof(Component).IsAssignableFrom(component.FieldType) && component.Name != "hints")
                        Add(type, component.Name, TypeName(component.FieldType), component.GetValue);
            }
            if (typeof(AdminToyBase).IsAssignableFrom(type))
                Add(typeof(AdminToyBase), "ServerParentId", "UInt32", b =>
                    b.transform.parent != null && b.transform.parent.TryGetComponent<NetworkIdentity>(out var parent)
                        ? parent.netId : 0u);
            if (typeof(Scp079CameraToy).IsAssignableFrom(type))
                Add(typeof(Scp079CameraToy), "Camera.SyncId", "UInt16", b => ((Scp079CameraToy)b).Camera.SyncId);
            return layouts[type] = list.ToArray();
        }

        static string Number(float v) => v.ToString("R", CultureInfo.InvariantCulture);
        string Reference(uint id)
        {
            if (id == 0) return "null (netId 0)";
            links.Add((1, id));
            return "netId " + id;
        }

        string Format(object value, string name, int depth = 0)
        {
            if (value == null || value is UnityEngine.Object obj && obj == null) return "null";
            if (depth > 6) return "…";
            switch (value)
            {
                case NetworkIdentity id: return Reference(id.netId);
                case NetworkBehaviour b: return Reference(b.netId) + " · " + b.GetType().Name;
                case GameObject go when go.TryGetComponent<NetworkIdentity>(out var id): return Reference(id.netId);
                case Component component:
                    var parent = component.GetComponentInParent<NetworkIdentity>();
                    return parent != null ? Reference(parent.netId) + " · " + component.GetType().Name : component.GetType().Name;
                case uint net when name == "_syncOwner" || name.EndsWith("NetId", StringComparison.OrdinalIgnoreCase)
                    || name == "ServerParentId": return Reference(net);
                case ItemIdentifier item:
                    if (item.SerialNumber != 0) links.Add((2, item.SerialNumber));
                    return item.TypeId + " #" + item.SerialNumber;
                case PickupSyncInfo p:
                    return $"{p.ItemId} #{p.Serial} · WeightKg={Number(p.WeightKg)} · SyncedFlags={p.SyncedFlags} · Locked={p.Locked} · InUse={p.InUse}";
                case Vector2 v: return $"({Number(v.x)}, {Number(v.y)})";
                case Vector3 v: return $"({Number(v.x)}, {Number(v.y)}, {Number(v.z)})";
                case Quaternion q: return $"({Number(q.x)}, {Number(q.y)}, {Number(q.z)}, {Number(q.w)})";
                case Color c: return $"RGBA({Number(c.r)}, {Number(c.g)}, {Number(c.b)}, {Number(c.a)})";
                case Enum e: return e + " (" + e.ToString("D") + ")";
                case float f: return Number(f);
                case double d: return d.ToString("R", CultureInfo.InvariantCulture);
                case string text: return "\"" + text + "\"";
                case IEnumerable collection:
                    var result = new StringBuilder("[");
                    int n = 0;
                    foreach (var entry in collection)
                    {
                        if (n++ != 0) result.Append(", ");
                        if (entry is KeyValuePair<uint, float> kv && name == "_playerInteractionDuration")
                            result.Append(Reference(kv.Key)).Append(" → ").Append(Number(kv.Value));
                        else result.Append(Format(entry, name, depth + 1));
                    }
                    return result.Append(']').ToString();
            }
            var type = value.GetType();
            if (type.IsPrimitive || value is decimal) return Convert.ToString(value, CultureInfo.InvariantCulture);
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
                return Format(type.GetProperty("Key").GetValue(value), name, depth + 1) + " → " +
                    Format(type.GetProperty("Value").GetValue(value), name, depth + 1);
            if (type.IsValueType)
            {
                var fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public);
                if (fields.Length > 0)
                    return string.Join(", ", fields.Select(f => f.Name + "=" + Format(f.GetValue(value), f.Name, depth + 1)));
            }
            return type.Name;
        }

        void Sample(uint id, Entity entity, byte slot, NetworkBehaviour behaviour, Field field)
        {
            encoded.Position = 0;
            links.Clear();
            try
            {
                var text = Format(field.Read(behaviour), field.Name);
                var bytes = Encoding.UTF8.GetBytes(text);
                encoded.WriteBytesAndSize(bytes);
                encoded.WriteUShort(checked((ushort)links.Count));
                foreach (var link in links) { encoded.WriteByte(link.Kind); encoded.WriteUInt(link.Id); }
            }
            catch (Exception e)
            {
                if (warned.Add(field.Id)) Logger.Warn($"Cannot inspect {field.Owner}.{field.Name}: {e.Message}");
                encoded.Position = 0;
                encoded.WriteBytesAndSize(Encoding.UTF8.GetBytes("<unavailable>"));
                encoded.WriteUShort(0);
            }
            int key = (slot << 16) | field.Id;
            var data = encoded.ToArraySegment();
            if (entity.Values.TryGetValue(key, out var previous) && previous.Length == data.Count)
            {
                int i = 0;
                while (i < previous.Length && previous[i] == data.Array[data.Offset + i]) i++;
                if (i == previous.Length) return;
            }
            entity.Values[key] = encoded.ToArray();
            changes.WriteByte(3);
            changes.WriteUInt(id);
            changes.WriteByte(slot);
            changes.WriteUShort(field.Id);
            changes.WriteBytes(data.Array, data.Offset, data.Count);
        }

        public void Capture()
        {
            changes.Position = 0;
            tick++;
            var area = Director.RecordingArea;
            foreach (var pair in NetworkServer.spawned)
            {
                var id = pair.Value;
                if (id == null || id.serverOnly || id.visible == Visibility.ForceHidden || id.NetworkBehaviours == null) continue;
                if (area != null && (id.TryGetComponent<ReferenceHub>(out var hub) ?
                    !area.Contains(hub) : !area.Contains(id.transform.position))) continue;
                if (!entities.TryGetValue(pair.Key, out var entity))
                {
                    entities.Add(pair.Key, entity = new Entity());
                    changes.WriteByte(1);
                    changes.WriteUInt(pair.Key);
                    changes.WriteString(id.name);
                }
                else if ((tick + pair.Key) % 64 != 0 && !WorldCapture.Changed(id))
                {
                    entity.Seen = tick;
                    continue;
                }
                entity.Seen = tick;
                var behaviours = id.NetworkBehaviours;
                for (int i = 0; i < behaviours.Length; i++)
                {
                    var b = behaviours[i];
                    if (b == null) continue;
                    var type = b.GetType();
                    if (type.FullName.IndexOf("HintDisplay", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        type.FullName.IndexOf("DisplayKit", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    foreach (var field in Layout(type)) Sample(pair.Key, entity, (byte)i, b, field);
                }
            }
            removed.Clear();
            foreach (var pair in entities)
                if (pair.Value.Seen != tick) removed.Add(pair.Key);
            foreach (uint id in removed)
            {
                entities.Remove(id);
                changes.WriteByte(0);
                changes.WriteUInt(id);
            }
        }

        public void Write(NetworkWriter writer) => writer.WriteArraySegmentAndSize(changes.ToArraySegment());
    }
}
