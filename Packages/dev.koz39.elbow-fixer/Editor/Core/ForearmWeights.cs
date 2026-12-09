// Forearm smoothing informed by Avatar Elbow Repair (MIT).
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace KOZ39.ElbowFixer
{
    internal readonly struct ForearmAxis
    {
        internal readonly float Length;
        private readonly Vector3 _elbow;
        private readonly Vector3 _direction;

        internal ForearmAxis(Matrix4x4 lowerBindpose, Vector3 handLocalPosition)
        {
            var meshFromLower = lowerBindpose.inverse;
            var axis = meshFromLower.MultiplyVector(handLocalPosition);
            _elbow = meshFromLower.MultiplyPoint3x4(Vector3.zero);
            Length = axis.magnitude;
            _direction = axis / Length;
        }

        internal float Position(Vector3 vertex) =>
            Mathf.Clamp01(Vector3.Dot(vertex - _elbow, _direction) / Length);
    }

    internal static class ForearmWeights
    {
        internal const int MaxInfluences = 4;
        internal const float RigidWeight = 0.999f;

        internal static (int Bone, float Weight)[] Slots(BoneWeight weight) =>
            new (int Bone, float Weight)[]
            {
                (weight.boneIndex0, weight.weight0),
                (weight.boneIndex1, weight.weight1),
                (weight.boneIndex2, weight.weight2),
                (weight.boneIndex3, weight.weight3),
            };

        internal static bool UsesAny(BoneWeight weight, ICollection<int> bones) =>
            (weight.weight0 > 0 && bones.Contains(weight.boneIndex0))
            || (weight.weight1 > 0 && bones.Contains(weight.boneIndex1))
            || (weight.weight2 > 0 && bones.Contains(weight.boneIndex2))
            || (weight.weight3 > 0 && bones.Contains(weight.boneIndex3));

        internal static HashSet<int> UsedIndices(BoneWeight[] weights)
        {
            var used = new HashSet<int>();

            foreach (var weight in weights)
            {
                foreach (var (bone, slotWeight) in Slots(weight))
                {
                    if (slotWeight > 0)
                    {
                        used.Add(bone);
                    }
                }
            }

            return used;
        }

        // RebindExistingTwist adds arm bones in this order, so it stays the order of first use.
        internal static Transform[] UsedBones(BoneWeight[] weights, Transform[] bones)
        {
            var used = new List<Transform>();
            var seen = new HashSet<Transform>();

            foreach (var weight in weights)
            {
                foreach (var (index, slotWeight) in Slots(weight))
                {
                    var bone =
                        slotWeight > 0 && index >= 0 && index < bones.Length ? bones[index] : null;

                    if (bone != null && seen.Add(bone))
                    {
                        used.Add(bone);
                    }
                }
            }

            return used.ToArray();
        }

        internal static float SourceWeight(BoneWeight weight, HashSet<int> sources) =>
            UsesAny(weight, sources)
                ? Slots(weight)
                    .Where(slot => slot.Weight > 0 && sources.Contains(slot.Bone))
                    .Sum(slot => slot.Weight)
                : 0;

        internal static bool TryRedistribute(
            BoneWeight weight,
            HashSet<int> sources,
            float sourceWeight,
            int[] nodes,
            float t,
            out BoneWeight result
        )
        {
            var influences = Others(weight, sources);
            var last = nodes.Length - 1;
            var phase = t * last;

            var smoothing =
                influences.Count <= 1
                    ? Mathf.SmoothStep(0, 1, Mathf.Min(phase, last - phase) * 2)
                    : 0;

            if (smoothing > 0)
            {
                var center = Mathf.FloorToInt(phase + 0.5f);
                var offset = phase - center;

                Add(
                    influences,
                    nodes[Mathf.Max(center - 1, 0)],
                    sourceWeight * smoothing * 0.5f * (0.5f - offset) * (0.5f - offset)
                );
                Add(
                    influences,
                    nodes[center],
                    sourceWeight * smoothing * (0.75f - offset * offset)
                );
                Add(
                    influences,
                    nodes[Mathf.Min(center + 1, last)],
                    sourceWeight * smoothing * 0.5f * (0.5f + offset) * (0.5f + offset)
                );
            }

            AddLinear(influences, nodes, t, sourceWeight * (1 - smoothing));

            var fits = influences.Count <= MaxInfluences;
            result = fits ? Pack(influences) : default;

            return fits;
        }

        internal static BoneWeight Nearest(
            BoneWeight weight,
            HashSet<int> sources,
            float sourceWeight,
            int[] nodes,
            float t
        )
        {
            var influences = Others(weight, sources);
            Add(influences, nodes[Mathf.RoundToInt(t * (nodes.Length - 1))], sourceWeight);

            return Pack(influences);
        }

        internal static BoneWeight Between(
            BoneWeight weight,
            HashSet<int> sources,
            float sourceWeight,
            int[] nodes,
            float t
        )
        {
            var influences = Others(weight, sources);
            AddLinear(influences, nodes, t, sourceWeight);

            if (influences.Count > MaxInfluences)
            {
                influences = Others(weight, sources);
                Add(influences, nodes[Mathf.CeilToInt(t * (nodes.Length - 1))], sourceWeight);
            }

            return Pack(influences);
        }

        internal static BoneWeight Rebind(BoneWeight weight, Dictionary<int, int> targets)
        {
            if (!UsesAny(weight, targets.Keys))
            {
                return weight;
            }

            var influences = new Dictionary<int, float>();

            foreach (var (bone, slotWeight) in Slots(weight))
            {
                Add(
                    influences,
                    targets.TryGetValue(bone, out var target) ? target : bone,
                    slotWeight
                );
            }

            return Pack(influences);
        }

        internal static BoneWeight KeepHidden(
            BoneWeight weight,
            int[] hidden,
            int[] nodes,
            int[][] mirrors
        )
        {
            const float Share = 0.001f;
            var influences = Slots(weight)
                .Where(slot => slot.Weight > 0)
                .ToDictionary(slot => slot.Bone, slot => slot.Weight);
            var shared = Math.Min(hidden.Length, MaxInfluences - influences.Count);

            for (var i = shared; i < hidden.Length; i++)
            {
                var heaviest = influences
                    .Where(influence => nodes.Contains(influence.Key))
                    .OrderByDescending(influence => influence.Value)
                    .Select(influence => influence.Key)
                    .DefaultIfEmpty(-1)
                    .First();

                if (heaviest < 0)
                {
                    break;
                }

                influences[mirrors[i][Array.IndexOf(nodes, heaviest)]] = influences[heaviest];
                influences.Remove(heaviest);
            }

            foreach (var bone in influences.Keys.ToArray())
            {
                influences[bone] *= 1 - Share * shared;
            }

            for (var i = 0; i < shared; i++)
            {
                influences[hidden[i]] = Share;
            }

            return Pack(influences);
        }

        internal static BoneWeight Mix(BoneWeight a, BoneWeight b)
        {
            var influences = new Dictionary<int, float>();

            foreach (var (bone, weight) in Slots(a).Concat(Slots(b)))
            {
                Add(influences, bone, weight * 0.5f);
            }

            var strongest = influences
                .OrderByDescending(influence => influence.Value)
                .Take(MaxInfluences)
                .ToArray();
            var sum = strongest.Sum(influence => influence.Value);

            return Pack(
                strongest.ToDictionary(
                    influence => influence.Key,
                    influence => influence.Value / sum
                )
            );
        }

        private static Dictionary<int, float> Others(BoneWeight weight, HashSet<int> sources) =>
            Slots(weight)
                .Where(slot => !sources.Contains(slot.Bone) && slot.Weight > 0)
                .GroupBy(slot => slot.Bone)
                .ToDictionary(group => group.Key, group => group.Sum(slot => slot.Weight));

        private static void Add(Dictionary<int, float> influences, int bone, float weight)
        {
            if (weight > 0)
            {
                influences.TryGetValue(bone, out var current);
                influences[bone] = current + weight;
            }
        }

        private static void AddLinear(
            Dictionary<int, float> influences,
            int[] nodes,
            float t,
            float weight
        )
        {
            var phase = t * (nodes.Length - 1);
            var first = Mathf.Min(Mathf.FloorToInt(phase), nodes.Length - 2);
            var fraction = phase - first;
            Add(influences, nodes[first], weight * (1 - fraction));
            Add(influences, nodes[first + 1], weight * fraction);
        }

        private static BoneWeight Pack(Dictionary<int, float> influences)
        {
            var sorted = influences
                .OrderByDescending(influence => influence.Value)
                .Concat(Enumerable.Repeat(new KeyValuePair<int, float>(0, 0), MaxInfluences))
                .ToArray();

            return new()
            {
                boneIndex0 = sorted[0].Key,
                weight0 = sorted[0].Value,
                boneIndex1 = sorted[1].Key,
                weight1 = sorted[1].Value,
                boneIndex2 = sorted[2].Key,
                weight2 = sorted[2].Value,
                boneIndex3 = sorted[3].Key,
                weight3 = sorted[3].Value,
            };
        }
    }
}
