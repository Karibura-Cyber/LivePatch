using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace LivePatch
{
    /// <summary>
    /// Values typed into a hot-added field live outside the object. Before a domain reload they are saved, and afterwards
    /// written into the real serialized field (or back into hot storage if the assembly was not recompiled).
    /// </summary>
    internal static class HotFieldTransfer
    {
        [Serializable] sealed class Box<T> { public T value; }
        [Serializable] sealed class Item { public string id, owner, name, json; }
        [Serializable] sealed class Items { public List<Item> list = new List<Item>(); }
        const string Key = "LivePatch.Fields";

        public static void Save()
        {
            var items = new Items();
            foreach (var type in PatchRuntime.Fields)
            {
                if (!typeof(UnityEngine.Object).IsAssignableFrom(type.Key) || type.Key.ContainsGenericParameters) continue;
                var fields = type.Value.Values.Where(f => f.Storage != null && f.IsSerialized && f.Kind != HotFieldKind.Removed).ToArray();
                if (fields.Length == 0) continue;
                foreach (var o in Resources.FindObjectsOfTypeAll(type.Key))
                    foreach (var f in fields)
                    {
                        object holder; if (!f.Storage.TryHolder(o, out holder)) continue;
                        try
                        {
                            var box = Activator.CreateInstance(typeof(Box<>).MakeGenericType(f.Storage.Value.FieldType));
                            box.GetType().GetField("value").SetValue(box, f.Storage.Value.GetValue(holder));
                            var json = JsonUtility.ToJson(box);
                            if (json.Length > 2) items.list.Add(new Item { id = GlobalObjectId.GetGlobalObjectIdSlow(o).ToString(), owner = type.Key.AssemblyQualifiedName, name = f.Name, json = json });
                        }
                        catch (Exception) { }
                    }
            }
            if (items.list.Count > 0) SessionState.SetString(Key, JsonUtility.ToJson(items));
        }

        /// <summary>Leaving Play mode recreates scene objects, so the Edit mode values are put back afterwards.</summary>
        public static void BeforePlay() { SessionState.EraseString(Key); Save(); SessionState.SetString(Key + ".Edit", SessionState.GetString(Key, "")); }
        public static void AfterPlay() { SessionState.SetString(Key, SessionState.GetString(Key + ".Edit", "")); Restore(); }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)] static void BeforeScene() { Restore(); }
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)] static void AfterScene() { Restore(); }

        /// <summary>Safe to call repeatedly; entries whose object is not loaded yet stay queued.</summary>
        public static void Restore()
        {
            var text = SessionState.GetString(Key, ""); if (text.Length == 0) return;
            var items = JsonUtility.FromJson<Items>(text); var waiting = new Items();
            foreach (var i in items.list)
            {
                GlobalObjectId id; var type = Type.GetType(i.owner);
                if (type == null || !GlobalObjectId.TryParse(i.id, out id)) continue;
                var o = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id);
                if (o == null) { waiting.list.Add(i); continue; }
                try
                {
                    var real = type.GetField(i.name, BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (real != null)
                    {
                        // {"value":X} becomes {"name":X}, which overwrites exactly one field.
                        JsonUtility.FromJsonOverwrite("{\"" + i.name + "\":" + i.json.Substring("{\"value\":".Length), o);
                        if (!Application.isPlaying) EditorUtility.SetDirty(o);
                        continue;
                    }
                    var hot = PatchRuntime.FieldsOf(type).FirstOrDefault(f => f.Owner == type && f.Name == i.name && f.Storage != null);
                    if (hot == null) continue;
                    var box = JsonUtility.FromJson(i.json, typeof(Box<>).MakeGenericType(hot.Storage.Value.FieldType));
                    hot.Storage.Value.SetValue(hot.Storage.Holder(o), box.GetType().GetField("value").GetValue(box));
                }
                catch (Exception) { }
            }
            if (waiting.list.Count > 0) SessionState.SetString(Key, JsonUtility.ToJson(waiting));
            else SessionState.EraseString(Key);
        }
    }
}
