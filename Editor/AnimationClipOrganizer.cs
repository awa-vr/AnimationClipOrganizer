using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using JetBrains.Annotations;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;

namespace AnimationClipOrganizer
{
    [InitializeOnLoad]
    static class Bootstrapper
    {
        const string ID = "com.awavr.animation-clip-organizer";

        static Bootstrapper()
        {
            var harmony = new Harmony(ID);
            harmony.UnpatchAll(ID);
            harmony.PatchAll(typeof(Bootstrapper).Assembly);
        }
    }

    // ──────────────────────────────────────────────────────────────────────────
    //  AdvancedDropdown subclass – builds the category tree from clip names
    // ──────────────────────────────────────────────────────────────────────────
    class ClipDropdown : AdvancedDropdown
    {
        class ClipItem : AdvancedDropdownItem
        {
            public AnimationClip Clip;

            public ClipItem(string name, AnimationClip clip) : base(name)
            {
                Clip = clip;
            }
        }

        readonly List<AnimationClip> _clips;
        readonly System.Action<AnimationClip> _onSelected;

        public ClipDropdown(AdvancedDropdownState state,
            List<AnimationClip> clips,
            System.Action<AnimationClip> onSelected)
            : base(state)
        {
            _clips = clips;
            _onSelected = onSelected;
            minimumSize = new Vector2(200, 300);
        }

        protected override AdvancedDropdownItem BuildRoot()
        {
            var root = new AdvancedDropdownItem("Animation Clips");

            foreach (var clip in _clips.OrderBy(c => c.name))
            {
                // Split on '_' to build folder hierarchy (ignore empty segments,
                // e.g. from names like "Idle_" or "run__fast")
                var parts = clip.name.Split('_')
                    .Where(p => !string.IsNullOrEmpty(p))
                    .ToArray();

                if (parts.Length == 0)
                {
                    // Degenerate name (only underscores) – show it as a flat leaf
                    root.AddChild(new ClipItem(clip.name, clip));
                    continue;
                }

                var parent = root;

                // Create / reuse folder nodes for all but the last segment
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    var folderName = parts[i];
                    var existing = parent.children.FirstOrDefault(c => c.name == folderName
                                                                       && c is not ClipItem);
                    if (existing == null)
                    {
                        existing = new AdvancedDropdownItem(folderName);
                        parent.AddChild(existing);
                    }

                    parent = existing;
                }

                // Leaf node
                parent.AddChild(new ClipItem(parts[^1], clip));
            }

            return root;
        }

        protected override void ItemSelected(AdvancedDropdownItem item)
        {
            if (item is ClipItem ci)
                _onSelected(ci.Clip);
        }
    }

    // ──────────────────────────────────────────────────────────────────────────
    //  Harmony patch
    // ──────────────────────────────────────────────────────────────────────────
    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    [HarmonyPatch]
    static class ClipSelectionDropDownPatch
    {
        // One shared AdvancedDropdownState so Unity remembers scroll/search between opens
        static readonly AdvancedDropdownState s_dropdownState = new AdvancedDropdownState();

        static MethodBase TargetMethod()
        {
            var t = typeof(EditorWindow).Assembly.GetType("UnityEditor.AnimEditor");
            return t?.GetMethod("ClipSelectionDropDownOnGUI",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        }

        static bool Prefix(object __instance)
        {
            var state = GetState(__instance);
            if (state == null) return true;

            var activeClip = GetActiveClip(state);
            var activeRootGameObject = GetActiveRootGameObject(state);
            var activeClipProperty = state.GetType()
                .GetProperty("activeAnimationClip",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

            var label = activeClip != null
                ? activeClip.name.Replace('_', '/')
                : "None";

            if (GUILayout.Button(label, EditorStyles.toolbarDropDown, GUILayout.MinWidth(100)))
            {
                var clips = GetClips(activeRootGameObject);

                if (clips.Count == 0)
                {
                    EditorUtility.DisplayDialog("No clips found",
                        "No AnimationClips found on this Animator.", "OK");
                    return false;
                }

                var dropdown = new ClipDropdown(s_dropdownState, clips, selected =>
                {
                    SetActiveClip(state, activeClipProperty, selected);
                    RepaintAnimationWindow();
                });

                dropdown.Show(GUILayoutUtility.GetLastRect());
            }

            // "Create New Clip" button – mirrors the original Unity Animation Window behaviour.
            // The original calls AnimationWindowUtility.CreateNewClip / AddClipToAnimationPlayerComponent
            // internally; we replicate that via reflection so the clip is saved to disk and wired into
            // the Animator controller exactly the same way.
            if (GUILayout.Button(EditorGUIUtility.IconContent("d_Toolbar Plus", "|Create New Clip"),
                    EditorStyles.toolbarButton, GUILayout.Width(24)))
            {
                CreateNewClip(activeRootGameObject, state, activeClipProperty);
            }

            return false;
        }

        /// <summary>
        /// Prompts the user to save a new .anim file, creates it, and adds it to the Animator
        /// controller on the given GameObject — matching the behaviour of the stock Unity button.
        /// </summary>
        static void CreateNewClip(GameObject rootGO, object state, PropertyInfo activeClipProperty)
        {
            var go = rootGO != null ? rootGO : Selection.activeGameObject;
            if (go == null)
            {
                EditorUtility.DisplayDialog("No GameObject selected",
                    "Please select a GameObject with an Animator before creating a clip.", "OK");
                return;
            }

            // Ask where to save the new clip (same dialog Unity uses)
            string message = $"Create a new animation for the game object '{go.name}':";
            string startDir = GetActiveFolderPath();
            string newPath = EditorUtility.SaveFilePanelInProject(
                "Create New Animation", "New Animation", "anim", message, startDir);

            if (string.IsNullOrEmpty(newPath))
                return; // user cancelled

            // Create the asset
            var newClip = new AnimationClip();
            AnimationClipSettings settings = AnimationUtility.GetAnimationClipSettings(newClip);
            settings.loopTime = false;
            AnimationUtility.SetAnimationClipSettings(newClip, settings);
            AssetDatabase.CreateAsset(newClip, newPath);

            // Wire it into the Animator — reuse Unity's own utility via reflection so we don't
            // have to duplicate the AnimatorController creation / override logic ourselves.
            // NOTE: the type lives in UnityEditorInternal, not UnityEditor.
            var utilType = typeof(EditorWindow).Assembly
                .GetType("UnityEditorInternal.AnimationWindowUtility");
            var addMethod = utilType?.GetMethod("AddClipToAnimationPlayerComponent",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

            Component player = go.GetComponent<Animator>() as Component
                               ?? go.GetComponent("Animation") as Component;

            bool added = false;
            if (addMethod != null && player != null)
            {
                try
                {
                    added = (bool)(addMethod.Invoke(null, new object[] { player, newClip }) ?? false);
                }
                catch (System.Exception e)
                {
                    Debug.LogWarning($"[AnimationClipOrganizer] Could not add clip via AnimationWindowUtility: {e.Message}");
                }
            }

            if (!added)
            {
                // Fallback: add directly via AnimatorController if reflection failed.
                // AddMotion alone only registers the clip in the controller's motion list,
                // so also create a state that actually uses it.
                var animator = go.GetComponent<Animator>();
                var ctrl = animator != null
                    ? animator.runtimeAnimatorController as UnityEditor.Animations.AnimatorController
                    : null;
                if (ctrl != null)
                {
                    ctrl.AddMotion(newClip);
                    var layer = ctrl.layers.FirstOrDefault();
                    if (layer?.stateMachine != null)
                    {
                        var newState = layer.stateMachine.AddState(newClip.name);
                        newState.motion = newClip;
                    }
                    added = true;
                }
            }

            if (!added)
            {
                EditorUtility.DisplayDialog("Could not add clip",
                    "The clip was saved to disk but could not be added to the Animator controller automatically. "
                    + "Please add it manually.", "OK");
            }

            // Select & highlight the new asset in the Project window
            AssetDatabase.SaveAssets();
            EditorGUIUtility.PingObject(newClip);

            // Switch the Animation Window to the new clip — same as the stock "+" button,
            // which immediately makes the freshly created clip the active one being edited.
            SetActiveClip(state, activeClipProperty, newClip);

            RepaintAnimationWindow();
        }

        // Safely set the Animation Window's active clip. Skips silently if the
        // property is missing or read-only (Unity internals can change between versions).
        static void SetActiveClip(object state, PropertyInfo prop, AnimationClip clip)
        {
            if (state == null || prop == null || !prop.CanWrite)
                return;

            prop.SetValue(state, clip);
        }

        // Returns the active folder in the Project window, falling back to "Assets".
        // ProjectWindowUtil.GetActiveFolderPath() is internal, so we call it via reflection.
        static string GetActiveFolderPath()
        {
            var method = typeof(EditorWindow).Assembly
                .GetType("UnityEditor.ProjectWindowUtil")
                ?.GetMethod("GetActiveFolderPath",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            return method?.Invoke(null, null) as string ?? "Assets";
        }

        static object GetState(object animEditor)
        {
            return animEditor.GetType()
                .GetProperty("state", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?.GetValue(animEditor);
        }

        static AnimationClip GetActiveClip(object state)
        {
            return state.GetType()
                .GetProperty("activeAnimationClip", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?.GetValue(state) as AnimationClip;
        }

        static GameObject GetActiveRootGameObject(object state)
        {
            return state.GetType()
                .GetProperty("activeRootGameObject", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?.GetValue(state) as GameObject;
        }

        static void RepaintAnimationWindow()
        {
            foreach (var window in Resources.FindObjectsOfTypeAll<EditorWindow>())
                if (window.GetType().Name == "AnimationWindow")
                    window.Repaint();
        }

        static List<AnimationClip> GetClips(GameObject go)
        {
            var clips = new List<AnimationClip>();
            var target = go ?? Selection.activeGameObject;

            var animator = target?.GetComponent<Animator>();
            if (animator != null && animator.runtimeAnimatorController != null)
            {
                var ctrl = animator.runtimeAnimatorController;
                while (ctrl is AnimatorOverrideController ov)
                    ctrl = ov.runtimeAnimatorController;

                clips.AddRange(ctrl.animationClips);
            }
            else
            {
                // Legacy Animation component – the Animation Window supports these too
                var legacy = target?.GetComponent<Animation>();
                if (legacy != null)
                    clips.AddRange(AnimationUtility.GetAnimationClips(legacy));
            }

            return clips.Distinct().ToList();
        }
    }
}