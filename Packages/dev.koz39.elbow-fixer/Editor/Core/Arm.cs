using System;
using System.Linq;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using static KOZ39.ElbowFixer.ElbowFixerException;
using static KOZ39.ElbowFixer.ElbowFixerLocalization;

namespace KOZ39.ElbowFixer
{
    internal sealed class ArmSide
    {
        internal static readonly ArmSide[] All =
        {
            new(
                "L",
                "labels.Left",
                HumanBodyBones.LeftUpperArm,
                HumanBodyBones.LeftLowerArm,
                HumanBodyBones.LeftHand
            ),
            new(
                "R",
                "labels.Right",
                HumanBodyBones.RightUpperArm,
                HumanBodyBones.RightLowerArm,
                HumanBodyBones.RightHand
            ),
        };

        internal readonly string Suffix;
        internal readonly string NameKey;
        internal readonly HumanBodyBones Upper;
        internal readonly HumanBodyBones Lower;
        internal readonly HumanBodyBones Hand;

        private ArmSide(
            string suffix,
            string nameKey,
            HumanBodyBones upper,
            HumanBodyBones lower,
            HumanBodyBones hand
        )
        {
            Suffix = suffix;
            NameKey = nameKey;
            Upper = upper;
            Lower = lower;
            Hand = hand;
        }
    }

    internal sealed class Arm
    {
        private const float MinForearmLength = 0.001f;
        private const float ScaleTolerance = 0.0001f;

        private const string PrefabulousTwistType =
            "Prefabulous.Universal.Common.Runtime.PrefabulousGenerateTwistBones";

        internal readonly string Suffix;
        internal readonly string Name;
        internal readonly Transform Upper;
        internal readonly Transform Lower;
        internal readonly Transform Hand;
        internal readonly Vector3 UpDirection;
        internal readonly float LowerArmTwist;
        private readonly ExistingTwist _existingTwist;

        private Arm(
            ArmSide side,
            string name,
            Transform upper,
            Transform lower,
            Transform hand,
            Vector3 upDirection,
            float lowerArmTwist,
            ExistingTwist existingTwist
        )
        {
            Suffix = side.Suffix;
            Name = name;
            Upper = upper;
            Lower = lower;
            Hand = hand;
            UpDirection = upDirection;
            LowerArmTwist = lowerArmTwist;
            _existingTwist = existingTwist;
        }

        internal static Arm[] Resolve(GameObject avatarRoot)
        {
            var animator = avatarRoot.GetComponent<Animator>();

            Require(
                avatarRoot.TryGetComponent<VRCAvatarDescriptor>(out _)
                    && animator != null
                    && animator.isHuman,
                "InvalidAvatar"
            );
            Require(
                !avatarRoot
                    .GetComponentsInChildren<Transform>(true)
                    .Any(t => t.name.StartsWith(TwistRig.NamePrefix, StringComparison.Ordinal)),
                "AlreadyFixed"
            );

            // ExistingTwist can miss twist bones Prefabulous adds later, so find its component.
            var prefabulousTwist = avatarRoot
                .GetComponentsInChildren<MonoBehaviour>(true)
                .FirstOrDefault(component =>
                    component != null && component.GetType().FullName == PrefabulousTwistType
                );
            Require(prefabulousTwist == null, "PrefabulousTwist", prefabulousTwist);

            var existingTwist = new ExistingTwist(avatarRoot);

            return ArmSide
                .All.Select(side =>
                    ResolveSide(avatarRoot.transform, animator, side, existingTwist)
                )
                .ToArray();
        }

        internal (Transform ArmBone, Transform Blocker) FindRebind(Transform bone) =>
            _existingTwist.FindRebind(bone, Upper, Lower, Hand);

        internal bool IsUpperPhysBone(Transform bone) =>
            bone.IsChildOf(Upper)
            && !bone.IsChildOf(Lower)
            && _existingTwist.IsInPhysBoneChain(bone);

        internal bool IsLowerPhysBone(Transform bone) =>
            bone != Lower
            && bone.IsChildOf(Lower)
            && !bone.IsChildOf(Hand)
            && _existingTwist.IsInPhysBoneChain(bone);

        internal bool IsHandPhysBone(Transform bone) =>
            bone.IsChildOf(Hand) && _existingTwist.IsInPhysBoneChain(bone);

        internal bool IsPlainLowerChild(Transform bone) =>
            bone.parent == Lower
            && bone != Hand
            && !ElbowFixerUtility.IsHiddenBone(bone)
            && !_existingTwist.IsInPhysBoneChain(bone);

        internal bool IsLowerArmCopy(Transform bone) =>
            _existingTwist.IsLowerArmCopy(bone, Lower, Hand);

        internal bool HoldsPhysBoneRoot(Transform bone) => _existingTwist.HoldsPhysBoneRoot(bone);

        internal Transform HungAncestor(Transform bone)
        {
            while (bone.parent != Lower && !IsLowerArmCopy(bone.parent))
            {
                bone = bone.parent;
            }

            return bone;
        }

        // The object a Modular Avatar toggle puts over kept bones sits at the LowerArm, but may be
        // turned like the outfit's bone, so the objects under it tell where it hangs.
        internal Vector3 HungPosition(Transform hungObject) =>
            hungObject.localPosition == Vector3.zero && hungObject.childCount > 0
                ? hungObject.Cast<Transform>().Select(HungPosition).Aggregate((a, b) => a + b)
                    / hungObject.childCount
                : hungObject.position;

        private static Arm ResolveSide(
            Transform avatarRoot,
            Animator animator,
            ArmSide side,
            ExistingTwist existingTwist
        )
        {
            var name = Text(side.NameKey);
            var upper = animator.GetBoneTransform(side.Upper);
            var lower = animator.GetBoneTransform(side.Lower);
            var hand = animator.GetBoneTransform(side.Hand);

            Require(upper != null && lower != null && hand != null, "MissingArmBones", name);
            Require(
                upper.IsChildOf(avatarRoot) && lower.parent == upper && hand.parent == lower,
                "IndirectArmChain",
                name
            );

            var forearm = lower.TransformVector(hand.localPosition);
            Require(forearm.magnitude > MinForearmLength, "ShortForearm", name);

            foreach (var t in hand.GetComponentsInParent<Transform>(true))
            {
                Require(IsUniformPositive(t.localScale), "UnsupportedScale", t);
            }

            Require(!existingTwist.IsRotationDriven(lower), "ExistingTwist", lower);
            Require(!existingTwist.IsRotationDriven(hand), "ExistingTwist", hand);

            var upDirection = Vector3.Cross(forearm.normalized, avatarRoot.forward);
            Require(upDirection.magnitude > 0.1f, lower, "ForearmParallel", name);

            return new(
                side,
                name,
                upper,
                lower,
                hand,
                upDirection.normalized,
                // Humanoid animation turns the LowerArm by this share of the hand twist.
                animator.avatar.humanDescription.lowerArmTwist,
                existingTwist
            );
        }

        private static bool IsUniformPositive(Vector3 scale) =>
            scale.x > 0
            && Mathf.Abs(scale.x - scale.y) < ScaleTolerance * scale.x
            && Mathf.Abs(scale.x - scale.z) < ScaleTolerance * scale.x;
    }
}
