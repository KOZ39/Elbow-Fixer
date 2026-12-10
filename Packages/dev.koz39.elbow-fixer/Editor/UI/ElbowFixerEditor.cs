using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.ui;
using UnityEditor;
using UnityEngine;
using static KOZ39.ElbowFixer.ElbowFixerLocalization;

namespace KOZ39.ElbowFixer
{
    [CustomEditor(typeof(ElbowFixer))]
    internal class ElbowFixerEditor : Editor
    {
        private SerializedProperty _targetMeshesProperty;
        private SerializedProperty _subdivideForearmProperty;

        // Unity creates a new editor on every selection, so the list is kept outside the editor.
        private static readonly Dictionary<
            ElbowFixer,
            (SkinnedMeshRenderer Mesh, Transform Blocker)[]
        > _skippedMeshes = new();

        private bool _isSkippedListExpanded = true;

        private void OnEnable()
        {
            _targetMeshesProperty = serializedObject.FindProperty(nameof(ElbowFixer.targetMeshes));
            _targetMeshesProperty.isExpanded = true;
            _subdivideForearmProperty = serializedObject.FindProperty(
                nameof(ElbowFixer.subdivideForearm)
            );
        }

        public override void OnInspectorGUI()
        {
            var fixer = (ElbowFixer)target;

            EditorGUILayout.LabelField(
                $"Version: {ElbowFixerPackageInfo.Version}",
                EditorStyles.boldLabel
            );
            EditorGUILayout.Space();

            var avatarRoot = ElbowFixerUtility.FindAvatarRoot(fixer);

            if (avatarRoot == null)
            {
                EditorGUILayout.HelpBox(Text("messages.NoAvatar"), MessageType.Warning);
            }
            else
            {
                var isIgnored = DrawIgnoredWarning(fixer, avatarRoot);

                using (new EditorGUI.DisabledScope(isIgnored))
                {
                    DrawSettings(avatarRoot);
                }

                if (!isIgnored)
                {
                    DrawMeshWarnings(fixer, avatarRoot);
                }
            }

            EditorGUILayout.Space();
            LanguageSwitcher.DrawImmediate();
        }

        private static bool DrawIgnoredWarning(ElbowFixer fixer, GameObject avatarRoot)
        {
            var (primaryFixer, fixers) = ElbowFixerUtility.FindFixers(avatarRoot);

            if (!fixers.Contains(fixer))
            {
                EditorGUILayout.HelpBox(Text("messages.Excluded"), MessageType.Warning);
                EditorGUILayout.Space();

                return true;
            }

            if (fixers.Length < 2)
            {
                return false;
            }

            var isIgnored = primaryFixer != fixer;

            using (new EditorGUILayout.HorizontalScope())
            {
                var message = Text(
                    isIgnored ? "messages.DuplicateIgnored" : "messages.DuplicateUsed"
                );
                EditorGUILayout.HelpBox(message, MessageType.Warning);

                if (
                    GUILayout.Button(
                        Text("buttons.Select"),
                        GUILayout.Width(80f),
                        GUILayout.ExpandHeight(true)
                    )
                )
                {
                    var gameObjects = fixers.Select(item => item.gameObject).ToArray();
                    Selection.objects = gameObjects;
                    EditorGUIUtility.PingObject(gameObjects[0]);
                }
            }

            EditorGUILayout.Space();

            return isIgnored;
        }

        private void DrawSettings(GameObject avatarRoot)
        {
            serializedObject.Update();

            EditorGUILayout.PropertyField(
                _subdivideForearmProperty,
                new GUIContent(Text("labels.SubdivideForearm"), Text("tooltips.SubdivideForearm"))
            );

            EditorGUILayout.Space();

            EditorGUILayout.PropertyField(
                _targetMeshesProperty,
                new GUIContent(Text("labels.TargetMeshes"), Text("tooltips.TargetMeshes")),
                true
            );

            if (GUILayout.Button(new GUIContent(Text("buttons.AutoAdd"), Text("tooltips.AutoAdd"))))
            {
                var current = Enumerable
                    .Range(0, _targetMeshesProperty.arraySize)
                    .Select(i =>
                        _targetMeshesProperty.GetArrayElementAtIndex(i).objectReferenceValue
                    )
                    .ToArray();

                var (targets, skipped) = TargetMeshes.Find(avatarRoot);
                _skippedMeshes[(ElbowFixer)target] = skipped;
                _isSkippedListExpanded = true;

                foreach (var mesh in targets.Where(mesh => !current.Contains(mesh)))
                {
                    _targetMeshesProperty.arraySize++;
                    _targetMeshesProperty
                        .GetArrayElementAtIndex(_targetMeshesProperty.arraySize - 1)
                        .objectReferenceValue = mesh;
                }
            }

            serializedObject.ApplyModifiedProperties();
        }

        private void DrawMeshWarnings(ElbowFixer fixer, GameObject avatarRoot)
        {
            var (meshes, skipped) = TargetMeshes.Select(avatarRoot, fixer);
            var problems = skipped.Concat(
                meshes.Select(mesh => (Mesh: mesh, Problem: MeshWeightPlan.FindMeshProblem(mesh)))
            );

            foreach (var (mesh, problem) in problems)
            {
                if (problem == null || problem == MeshWeightPlan.MeshNotReadable)
                {
                    continue;
                }

                var key =
                    problem == MeshWeightPlan.MissingMesh ? "messages.NoMesh" : "errors." + problem;
                EditorGUILayout.HelpBox(Text(key, mesh.name), MessageType.Warning);
            }

            DrawSkippedMeshes(fixer);
        }

        private void DrawSkippedMeshes(ElbowFixer fixer)
        {
            if (!_skippedMeshes.TryGetValue(fixer, out var found))
            {
                return;
            }

            var skipped = found
                .Where(item =>
                    item.Mesh != null
                    && item.Blocker != null
                    && !fixer.targetMeshes.Contains(item.Mesh)
                )
                .ToArray();

            if (skipped.Length == 0)
            {
                return;
            }

            using (new EditorGUI.IndentLevelScope())
            {
                _isSkippedListExpanded = EditorGUILayout.Foldout(
                    _isSkippedListExpanded,
                    Text("labels.SkippedMeshes", skipped.Length),
                    true
                );
            }

            if (!_isSkippedListExpanded)
            {
                return;
            }

            using (new EditorGUI.DisabledScope(true))
            {
                using (new EditorGUI.IndentLevelScope())
                {
                    EditorGUILayout.LabelField(
                        Text("messages.SkippedExistingTwist"),
                        EditorStyles.wordWrappedMiniLabel
                    );
                }

                foreach (var (mesh, blocker) in skipped)
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        GUILayout.Space(15f);
                        EditorGUILayout.ObjectField(mesh, typeof(SkinnedMeshRenderer), true);
                        EditorGUILayout.ObjectField(blocker, typeof(Transform), true);
                    }
                }
            }
        }
    }
}
