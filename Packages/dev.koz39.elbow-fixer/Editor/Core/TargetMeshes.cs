using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace KOZ39.ElbowFixer
{
    internal static class TargetMeshes
    {
        private const int MinForearmVertices = 20;
        private const float MinForearmReach = 0.3f;

        private const string MergeArmatureType =
            "nadena.dev.modular_avatar.core.ModularAvatarMergeArmature";

        internal static (
            SkinnedMeshRenderer[] Meshes,
            (SkinnedMeshRenderer Mesh, string Problem)[] Skipped
        ) Select(GameObject avatarRoot, ElbowFixer fixer)
        {
            var selected = fixer
                .targetMeshes.Where(renderer => renderer != null)
                .Distinct()
                .Select(renderer =>
                    (Mesh: renderer, Problem: FindSelectionProblem(renderer, avatarRoot.transform))
                )
                .ToArray();

            return (
                selected.Where(item => item.Problem == null).Select(item => item.Mesh).ToArray(),
                selected.Where(item => item.Problem != null).ToArray()
            );
        }

        internal static string FindSelectionProblem(
            SkinnedMeshRenderer renderer,
            Transform avatarRoot
        )
        {
            if (!ElbowFixerUtility.BelongsToAvatar(renderer.transform, avatarRoot))
            {
                return "MeshOutsideAvatar";
            }

            if (ElbowFixerUtility.IsEditorOnly(renderer.transform, avatarRoot))
            {
                return "MeshEditorOnly";
            }

            return renderer.TryGetComponent<Cloth>(out _) ? "ClothNotSupported" : null;
        }

        internal static (
            SkinnedMeshRenderer[] Targets,
            (SkinnedMeshRenderer Mesh, Transform Blocker)[] Skipped
        ) Find(GameObject avatarRoot)
        {
            var animator = avatarRoot.GetComponent<Animator>();

            if (animator == null || !animator.isHuman)
            {
                return (
                    Array.Empty<SkinnedMeshRenderer>(),
                    Array.Empty<(SkinnedMeshRenderer, Transform)>()
                );
            }

            var arms = ArmSide
                .All.Select(side =>
                    (
                        Lower: animator.GetBoneTransform(side.Lower),
                        Hand: animator.GetBoneTransform(side.Hand)
                    )
                )
                .Where(arm => arm.Lower != null && arm.Hand != null)
                .ToArray();
            var existingTwist = new ExistingTwist(avatarRoot);
            var targets = new List<SkinnedMeshRenderer>();
            var skipped = new List<(SkinnedMeshRenderer Mesh, Transform Blocker)>();

            var candidates = avatarRoot
                .GetComponentsInChildren<SkinnedMeshRenderer>(true)
                .Where(renderer =>
                    FindSelectionProblem(renderer, avatarRoot.transform) == null
                    && renderer.sharedMesh != null
                )
                .Select(renderer =>
                {
                    var weights = renderer.sharedMesh.boneWeights;
                    var source = PrefabUtility.GetCorrespondingObjectFromOriginalSource(renderer);

                    // A body mesh baked to its own asset still has the model's renderer as source.
                    return (
                        Renderer: renderer,
                        Weights: weights,
                        Model: AssetDatabase.GetAssetPath(
                            source != null ? (UnityEngine.Object)source : renderer.sharedMesh
                        ),
                        UsedBones: ForearmWeights.UsedBones(weights, renderer.bones)
                    );
                })
                .ToArray();

            foreach (var (renderer, weights, model, usedBones) in candidates)
            {
                var mesh = renderer.sharedMesh;
                var bones = renderer.bones;
                var bindposes = mesh.bindposes;
                var vertices = mesh.vertices;
                var follows = false;
                Transform blocker = null;

                foreach (var arm in arms)
                {
                    bool IsTwist(Transform bone) =>
                        bone.parent == arm.Lower && existingTwist.IsRotationDriven(bone);

                    // A mesh from the model of a mesh that weights the avatar's twist bones leaves
                    // them out on purpose, to keep a loose sleeve from twisting.
                    // An outfit merged onto the armature by hand comes from another model.
                    var leavesOutTwists =
                        model != ""
                        && !usedBones.Any(IsTwist)
                        && candidates
                            .Where(other => other.Renderer != renderer && other.Model == model)
                            .SelectMany(other => other.UsedBones)
                            .Any(IsTwist);
                    var forearm = FindForearm(
                        bones,
                        bindposes,
                        usedBones,
                        arm,
                        leavesOutTwists,
                        existingTwist
                    );

                    if (forearm == null)
                    {
                        continue;
                    }

                    var (sources, bindpose, hand, forearmBlocker) = forearm.Value;
                    follows |= FollowsForearm(
                        sources.ToHashSet(),
                        bindpose,
                        hand,
                        vertices,
                        weights
                    );
                    blocker ??= forearmBlocker;
                }

                if (!follows)
                {
                    continue;
                }

                if (blocker == null)
                {
                    targets.Add(renderer);
                }
                else
                {
                    skipped.Add((renderer, blocker));
                }
            }

            return (targets.ToArray(), skipped.ToArray());
        }

        private static (
            int[] Sources,
            Matrix4x4 Bindpose,
            Transform Hand,
            Transform Blocker
        )? FindForearm(
            Transform[] bones,
            Matrix4x4[] bindposes,
            Transform[] usedBones,
            (Transform Lower, Transform Hand) arm,
            bool leavesOutTwists,
            ExistingTwist existingTwist
        )
        {
            var lower = usedBones
                .Select(bone =>
                    bone.GetComponentsInParent<Transform>(true)
                        .FirstOrDefault(t => IsArmBone(t, arm.Lower))
                )
                .FirstOrDefault(t => t != null);

            if (lower == null || lower.parent == null)
            {
                return null;
            }

            if (lower == arm.Lower && leavesOutTwists)
            {
                return null;
            }

            var hand =
                lower == arm.Lower
                    ? arm.Hand
                    : lower.Cast<Transform>().FirstOrDefault(child => IsArmBone(child, arm.Hand));
            var reboundBones = new List<Transform>();
            Transform blocker = null;

            foreach (var bone in usedBones)
            {
                var rebind = FindRebind(bone, lower.parent, lower, hand, arm, existingTwist);
                blocker ??= rebind.Blocker;

                if (rebind.ArmBone == lower)
                {
                    reboundBones.Add(bone);
                }
            }

            var sources = Enumerable
                .Range(0, Math.Min(bones.Length, bindposes.Length))
                .Where(i => bones[i] == lower || reboundBones.Contains(bones[i]))
                .ToArray();

            if (sources.Length == 0)
            {
                return null;
            }

            var lowerIndex = Array.IndexOf(bones, lower);
            var bindpose =
                lowerIndex >= 0 && lowerIndex < bindposes.Length
                    ? bindposes[lowerIndex]
                    : MeshWeightPlan.BindposeFrom(lower, bones[sources[0]], bindposes[sources[0]]);

            return (sources, bindpose, hand != null ? hand : arm.Hand, blocker);
        }

        private static (Transform ArmBone, Transform Blocker) FindRebind(
            Transform bone,
            Transform upper,
            Transform lower,
            Transform hand,
            (Transform Lower, Transform Hand) arm,
            ExistingTwist existingTwist
        )
        {
            var own = existingTwist.FindRebind(bone, upper, lower, hand);
            var avatarUpper = arm.Lower.parent;

            if (
                own.ArmBone != null
                || own.Blocker != null
                || upper == avatarUpper
                || !bone.IsChildOf(upper)
            )
            {
                return own;
            }

            foreach (
                var t in bone.GetComponentsInParent<Transform>(true).TakeWhile(t => t != upper)
            )
            {
                var merged = avatarUpper.Find(MergedPath(t, upper));

                if (merged == null)
                {
                    continue;
                }

                if (t != bone)
                {
                    return (null, existingTwist.Find(merged, avatarUpper, arm.Lower, arm.Hand));
                }

                var (armBone, blocker) = existingTwist.FindRebind(
                    merged,
                    avatarUpper,
                    arm.Lower,
                    arm.Hand
                );

                return (
                    armBone == null ? null
                    : armBone == arm.Lower ? lower
                    : upper,
                    blocker
                );
            }

            return (null, null);
        }

        private static bool IsArmBone(Transform bone, Transform avatarBone) =>
            bone != null && (bone == avatarBone || MergedName(bone) == avatarBone.name);

        private static string MergedPath(Transform bone, Transform root) =>
            string.Join(
                "/",
                bone.GetComponentsInParent<Transform>(true)
                    .TakeWhile(t => t != root)
                    .Reverse()
                    .Select(MergedName)
            );

        // Modular Avatar pairs outfit bones with avatar bones by name without the Merge Armature's
        // prefix and suffix.
        private static string MergedName(Transform bone)
        {
            var merge = bone.GetComponentsInParent<MonoBehaviour>(true)
                .FirstOrDefault(component =>
                    component != null && component.GetType().FullName == MergeArmatureType
                );

            if (merge == null)
            {
                return bone.name;
            }

            var prefix = merge.GetType().GetField("prefix")?.GetValue(merge) as string ?? "";
            var suffix = merge.GetType().GetField("suffix")?.GetValue(merge) as string ?? "";
            var name = bone.name;

            return
                name.Length > prefix.Length + suffix.Length
                && name.StartsWith(prefix, StringComparison.Ordinal)
                && name.EndsWith(suffix, StringComparison.Ordinal)
                ? name.Substring(prefix.Length, name.Length - prefix.Length - suffix.Length)
                : name;
        }

        private static bool FollowsForearm(
            HashSet<int> sources,
            Matrix4x4 bindpose,
            Transform hand,
            Vector3[] vertices,
            BoneWeight[] weights
        )
        {
            var forearm = new ForearmAxis(bindpose, hand.localPosition);

            // Negated so that NaN also fails.
            if (!(forearm.Length > 0))
            {
                return false;
            }

            var count = 0;
            var blended = false;
            var min = float.MaxValue;
            var max = 0f;

            for (var v = 0; v < vertices.Length && v < weights.Length; v++)
            {
                var weight = ForearmWeights.SourceWeight(weights[v], sources);

                if (weight <= 0)
                {
                    continue;
                }

                var t = forearm.Position(vertices[v]);
                count++;
                blended |= weight < ForearmWeights.RigidWeight;
                min = Mathf.Min(min, t);
                max = Mathf.Max(max, t);
            }

            // A rigid mesh short along the forearm, such as a bracelet, turns as one with the twist
            // bone at its position.
            return count >= MinForearmVertices
                && max >= MinForearmReach
                && (blended || max - min <= MeshWeightPlan.MaxAccessorySpan);
        }
    }
}
