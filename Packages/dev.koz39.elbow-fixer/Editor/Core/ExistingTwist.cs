using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Animations;
using VRC.Dynamics;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;

namespace KOZ39.ElbowFixer
{
    internal sealed class ExistingTwist
    {
        private const float CopyTolerance = 0.02f;

        private readonly ILookup<Transform, Transform[]> _sources;
        private readonly HashSet<Transform> _physBoneDriven;
        private readonly HashSet<Transform> _physBoneRoots;

        // Position and scale constraints cannot twist the forearm. Modular Avatar adds scale
        // constraints under the forearm to hide mesh sections that Shape Changer toggles.
        internal ExistingTwist(GameObject avatarRoot)
        {
            var unityConstraints = avatarRoot
                .GetComponentsInChildren<IConstraint>(true)
                .Where(constraint =>
                    !(constraint is PositionConstraint || constraint is ScaleConstraint)
                )
                .Select(constraint =>
                    (
                        Driven: ((Component)constraint).transform,
                        Sources: Enumerable
                            .Range(0, constraint.sourceCount)
                            .Select(i => constraint.GetSource(i).sourceTransform)
                            .ToArray()
                    )
                );
            var vrcConstraints = avatarRoot
                .GetComponentsInChildren<VRCConstraintBase>(true)
                .Where(constraint =>
                    !(constraint is VRCPositionConstraint || constraint is VRCScaleConstraint)
                )
                .Select(constraint =>
                    (
                        // A VRC constraint can drive another object than the one it is on.
                        Driven: constraint.TargetTransform != null
                            ? constraint.TargetTransform
                            : constraint.transform,
                        Sources: Enumerable
                            .Range(0, constraint.Sources.Count)
                            .Select(i => constraint.Sources[i].SourceTransform)
                            .ToArray()
                    )
                );

            _sources = unityConstraints
                .Concat(vrcConstraints)
                .ToLookup(constraint => constraint.Driven, constraint => constraint.Sources);
            var physBones = avatarRoot.GetComponentsInChildren<VRCPhysBone>(true);
            _physBoneRoots = physBones.Select(physBone => physBone.GetRootTransform()).ToHashSet();
            _physBoneDriven = physBones
                .SelectMany(physBone =>
                {
                    var root = physBone.GetRootTransform();

                    return root.GetComponentsInChildren<Transform>(true)
                        .Where(t =>
                            t != root
                            && !physBone.ignoreTransforms.Any(ignored =>
                                ignored != null && t.IsChildOf(ignored)
                            )
                        );
                })
                .ToHashSet();
        }

        internal bool IsRotationDriven(Transform bone) => _sources.Contains(bone);

        // Modular Avatar adds its hidden bones to the ignoreTransforms of the chain they copy.
        internal bool IsInPhysBoneChain(Transform bone)
        {
            var copied = ElbowFixerUtility.CopiedBone(bone);

            return _physBoneDriven.Contains(copied) || _physBoneRoots.Contains(copied);
        }

        // A chain moves with the Modular Avatar toggle object over its root and keeps the toggle.
        internal bool HoldsPhysBoneRoot(Transform bone) =>
            _physBoneRoots.Contains(bone)
            || (IsAtParent(bone) && bone.Cast<Transform>().Any(HoldsPhysBoneRoot));

        // Modular Avatar's hidden bones are named after a shape key, which may mention twist.
        internal Transform Find(Transform bone, Transform upper, Transform lower, Transform hand)
        {
            if (!bone.IsChildOf(upper) || (hand != null && bone.IsChildOf(hand)))
            {
                return null;
            }

            var ancestors = bone.GetComponentsInParent<Transform>(true);

            if (!bone.IsChildOf(lower))
            {
                return ancestors
                    .TakeWhile(t => t != upper)
                    .FirstOrDefault(t => TurnsWith(t, lower));
            }

            return ancestors
                .TakeWhile(t => t != lower)
                .FirstOrDefault(t =>
                    (
                        !ElbowFixerUtility.IsHiddenBone(t)
                        && t.name.Contains("twist", StringComparison.OrdinalIgnoreCase)
                    ) || IsRotationDriven(t)
                );
        }

        // Rebinding would cost a bone under a twist bone, like a PhysBone chain, its motion.
        internal (Transform ArmBone, Transform Blocker) FindRebind(
            Transform bone,
            Transform upper,
            Transform lower,
            Transform hand
        )
        {
            if (hand != null && IsLowerArmCopy(bone, lower, hand))
            {
                return (lower, null);
            }

            var twist = Find(bone, upper, lower, hand);

            if (twist == null)
            {
                return (null, null);
            }

            return twist == bone ? (bone.IsChildOf(lower) ? lower : upper, null) : (null, twist);
        }

        // Modular Avatar keeps an outfit bone it doesn't merge, such as one with other components,
        // under the avatar bone its name matches.
        // Sleeve weights on a kept lower arm then sit on a bone that only follows the LowerArm.
        internal bool IsLowerArmCopy(Transform bone, Transform lower, Transform hand) =>
            HangsOn(bone, lower)
            && bone.name.Contains(lower.name, StringComparison.Ordinal)
            && !ElbowFixerUtility.IsHiddenBone(bone)
            && !IsRotationDriven(bone)
            && !_physBoneDriven.Contains(bone)
            && Vector3.Distance(bone.position, lower.position)
                < CopyTolerance * Vector3.Distance(hand.position, lower.position);

        // Modular Avatar puts the kept bones of an outfit whose active state is animated under an
        // object at the avatar bone's place, and the animation toggles that object.
        private static bool HangsOn(Transform bone, Transform lower)
        {
            var parent = bone.parent;

            while (parent != null && parent != lower && IsAtParent(parent))
            {
                parent = parent.parent;
            }

            return parent == lower;
        }

        private static bool IsAtParent(Transform t) =>
            t.localPosition == Vector3.zero
            && t.localRotation == Quaternion.identity
            && t.localScale == Vector3.one;

        private bool TurnsWith(Transform bone, Transform lower) =>
            _sources[bone]
                .Any(sources => sources.Any(source => source != null && source.IsChildOf(lower)));
    }
}
