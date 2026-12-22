using System.Linq;
using UnityEditor;
using UnityEngine;

namespace LivePatch
{
    internal sealed class StatusWindow : EditorWindow
    {
        Vector2 _scroll;

        [MenuItem("Tools/LivePatch/Status", priority = 1)]
        static void Open() { GetWindow<StatusWindow>("LivePatch").minSize = new Vector2(340, 220); }

        internal static void Refresh() { foreach (var w in Resources.FindObjectsOfTypeAll<StatusWindow>()) w.Repaint(); }

        void OnInspectorUpdate() { Repaint(); }

        void OnGUI()
        {
            EditorGUILayout.LabelField("Status", HotReload.Status, EditorStyles.wordWrappedLabel);
            EditorGUILayout.LabelField("Patches", PatchRuntime.Applied.ToString());
            if (!string.IsNullOrEmpty(HotReload.Problem)) EditorGUILayout.HelpBox(HotReload.Problem, MessageType.Warning);
            EditorGUILayout.Space();

            EditorGUI.BeginChangeCheck();
            var on = EditorGUILayout.ToggleLeft("Enabled", HotReload.Enabled);
            if (EditorGUI.EndChangeCheck()) { HotReload.Enabled = on; HotReload.FullReload(); }
            HotReload.AutoFull = EditorGUILayout.ToggleLeft("Full reload automatically when needed", HotReload.AutoFull);
            HotReload.LogReloads = EditorGUILayout.ToggleLeft("Log every reload to the Console", HotReload.LogReloads);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Full Reload")) HotReload.FullReload();
                if (GUILayout.Button("Restart server")) HotReload.Restart();
            }
            EditorGUILayout.Space();
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            foreach (var h in HotReload.History.ToArray()) EditorGUILayout.LabelField(h, EditorStyles.miniLabel);
            EditorGUILayout.EndScrollView();
        }
    }
}
