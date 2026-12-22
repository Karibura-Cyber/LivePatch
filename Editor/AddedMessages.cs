using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.LowLevel;

namespace LivePatch
{
    /// <summary>
    /// Unity decides which messages a script receives when the domain loads, so an Update() added later would never be
    /// called. In Play mode, this calls newly added Update, LateUpdate and FixedUpdate methods from the player loop.
    /// </summary>
    internal static class AddedMessages
    {
        sealed class Entry { public Type Owner; public string Name; public Action<object> Call; public List<MonoBehaviour> Targets = new List<MonoBehaviour>(); public float NextScan; }
        static readonly List<Entry> Entries = new List<Entry>();
        static readonly string[] NotDriven = { "Awake", "Start", "OnEnable", "OnDisable", "OnDestroy", "OnGUI", "OnDrawGizmos", "OnValidate", "OnCollisionEnter", "OnCollisionExit", "OnCollisionStay", "OnTriggerEnter", "OnTriggerExit", "OnTriggerStay", "OnCollisionEnter2D", "OnCollisionExit2D", "OnTriggerEnter2D", "OnTriggerExit2D" };

        struct HotUpdate { } struct HotLateUpdate { } struct HotFixedUpdate { }

        public static void Register(IEnumerable<AddedMethod> added)
        {
            foreach (var a in added)
            {
                if (!typeof(MonoBehaviour).IsAssignableFrom(a.Owner)) continue;
                if (NotDriven.Contains(a.Name)) Debug.LogWarning("[LivePatch] " + a.Owner.Name + "." + a.Name + ": Unity starts sending this message after a full reload");
                if (a.Name != "Update" && a.Name != "LateUpdate" && a.Name != "FixedUpdate") continue;
                if (a.Method.ReturnType != typeof(void) || a.Method.GetParameters().Length != 1) continue;
                var call = (Action<object>)typeof(AddedMessages).GetMethod("Wrap", BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(a.Owner).Invoke(null, new object[] { a.Method });
                Entries.Add(new Entry { Owner = a.Owner, Name = a.Name, Call = call });
            }
            if (EditorApplication.isPlaying) Install();
        }

        static Action<object> Wrap<T>(MethodInfo m) where T : class { var d = (Action<T>)Delegate.CreateDelegate(typeof(Action<T>), m); return o => d((T)o); }

        public static void Install()
        {
            if (Entries.Count == 0) return;
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            var changed = Insert(ref loop, typeof(UnityEngine.PlayerLoop.Update), typeof(HotUpdate), () => Run("Update"));
            changed |= Insert(ref loop, typeof(UnityEngine.PlayerLoop.PreLateUpdate), typeof(HotLateUpdate), () => Run("LateUpdate"));
            changed |= Insert(ref loop, typeof(UnityEngine.PlayerLoop.FixedUpdate), typeof(HotFixedUpdate), () => Run("FixedUpdate"));
            if (changed) PlayerLoop.SetPlayerLoop(loop);
        }

        static bool Insert(ref PlayerLoopSystem loop, Type phase, Type id, PlayerLoopSystem.UpdateFunction run)
        {
            for (int i = 0; i < loop.subSystemList.Length; i++)
            {
                if (loop.subSystemList[i].type != phase) continue;
                var list = (loop.subSystemList[i].subSystemList ?? new PlayerLoopSystem[0]).ToList();
                if (list.Any(s => s.type == id)) return false;
                list.Add(new PlayerLoopSystem { type = id, updateDelegate = run });
                loop.subSystemList[i].subSystemList = list.ToArray();
                return true;
            }
            return false;
        }

        static void Run(string name)
        {
            if (!Application.isPlaying) return;
            for (int i = 0; i < Entries.Count; i++)
            {
                var e = Entries[i]; if (e.Name != name) continue;
                if (Time.realtimeSinceStartup >= e.NextScan)
                {
                    e.NextScan = Time.realtimeSinceStartup + 0.25f; e.Targets.Clear();
                    foreach (var o in Resources.FindObjectsOfTypeAll(e.Owner)) { var b = (MonoBehaviour)o; if (b.gameObject.scene.IsValid() && !Overridden(b.GetType(), e)) e.Targets.Add(b); }
                }
                foreach (var t in e.Targets) if (t != null && t.isActiveAndEnabled) try { e.Call(t); } catch (Exception x) { Debug.LogException(x, t); }
            }
        }

        // Unity only sends a message to the most derived implementation.
        static bool Overridden(Type t, Entry e)
        {
            for (; t != null && t != e.Owner; t = t.BaseType)
                if (t.GetMethod(e.Name, BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) != null || Entries.Any(x => x.Owner == t && x.Name == e.Name)) return true;
            return false;
        }
    }
}
