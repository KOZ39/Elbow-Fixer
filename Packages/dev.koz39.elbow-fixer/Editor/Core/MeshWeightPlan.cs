using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using nadena.dev.ndmf;
using UnityEngine;
using static KOZ39.ElbowFixer.ElbowFixerException;

namespace KOZ39.ElbowFixer
{
    internal sealed class MeshWeightPlan
    {
        // Float error grows with the avatar's size, about 0.0003 mm per meter of height, so this
        // lets avatars a few hundred meters tall through while still catching a wrong bindpose.
        private const float MaxRestDrift = 0.0001f;

        private const float MaxRingSpacing = 0.08f;
        private const int MaxSubdivisionLevels = 3;
        private const float MaxHiddenRadius = 0.5f;

        internal readonly SkinnedMeshRenderer Renderer;
        internal readonly Dictionary<Transform, float> ChainNodes = new();
        private readonly int[] _lowerIndices;
        private readonly ForearmAxis[] _axes;
        private readonly List<int> _skinnedSides = new();
        private readonly List<(int Side, int BoneIndex)> _hiddenSections = new();
        private readonly Dictionary<int, int> _hiddenCopies = new();
        private readonly Dictionary<Transform, Transform> _hiddenUpperCopies = new();
        private readonly Dictionary<int, Matrix4x4> _restCorrections = new();
        private readonly Vector3[] _normals;
        private readonly Vector4[] _tangents;
        private Vector3[] _vertices;
        private BoneWeight[] _weights;
        private ForearmSubdivision _subdivision;
        private Transform[] _bones;
        private Matrix4x4[] _bindposes;

        internal int RedistributedCount { get; private set; }
        internal int AddedVertexCount { get; private set; }
        internal int MirrorCount { get; private set; }
        internal bool IsSkin { get; }

        private MeshWeightPlan(
            SkinnedMeshRenderer renderer,
            Vector3[] vertices,
            BoneWeight[] weights,
            int armCount,
            bool isSkin
        )
        {
            Renderer = renderer;
            _normals = renderer.sharedMesh.normals;
            _tangents = renderer.sharedMesh.tangents;
            _vertices = vertices;
            _weights = weights;
            _lowerIndices = Enumerable.Repeat(-1, armCount).ToArray();
            _axes = new ForearmAxis[armCount];
            IsSkin = isSkin;
        }

        internal static MeshWeightPlan Create(
            SkinnedMeshRenderer renderer,
            Arm[] arms,
            bool isSkin,
            bool subdivide,
            HashSet<Transform> movableRoots,
            Func<Transform, bool> isAnimated,
            Func<string, bool> isShapeAnimated
        )
        {
            var problem = MeshValidation.FindProblem(renderer);
            Require(problem == null, problem, renderer);

            var mesh = renderer.sharedMesh;
            var bones = renderer.bones;
            var bindposes = mesh.bindposes;
            var vertices = mesh.vertices;
            var weights = mesh.boneWeights;
            MeshValidation.Validate(renderer, mesh, bones, bindposes, vertices, weights);

            var plan = new MeshWeightPlan(renderer, vertices, weights, arms.Length, isSkin);
            (bones, bindposes) = plan.RebindExistingTwist(bones, bindposes, arms, isAnimated);
            plan._bones = bones;
            plan._bindposes = bindposes;

            for (var side = 0; side < arms.Length; side++)
            {
                var arm = arms[side];
                plan.ResolveLower(side, arm, bones, bindposes);

                for (var boneIndex = 0; boneIndex < bones.Length; boneIndex++)
                {
                    if (plan.IsHiddenSectionOf(side, arm, bones[boneIndex], isAnimated))
                    {
                        plan._hiddenSections.Add((side, boneIndex));
                    }
                }
            }

            for (var boneIndex = 0; boneIndex < bones.Length; boneIndex++)
            {
                var bone = bones[boneIndex];
                var copied =
                    bone != null && ElbowFixerUtility.IsHiddenBone(bone)
                        ? Array.IndexOf(
                            bones,
                            plan._hiddenUpperCopies.GetValueOrDefault(
                                bone,
                                ElbowFixerUtility.CopiedBone(bone)
                            )
                        )
                        : -1;

                if (
                    copied >= 0
                    && plan._hiddenSections.All(section => section.BoneIndex != boneIndex)
                )
                {
                    plan._hiddenCopies[boneIndex] = copied;
                }
            }

            if (subdivide)
            {
                plan.Subdivide(mesh, arms, isShapeAnimated);
            }

            var firstNode = bones.Length;
            var supportNodes = new int[arms.Length][];

            for (var side = 0; side < arms.Length; side++)
            {
                if (plan._lowerIndices[side] >= 0 && plan.HasSourceWeight(side))
                {
                    plan._skinnedSides.Add(side);
                    supportNodes[side] = Nodes(firstNode);
                    firstNode += TwistRig.SupportCount;
                }
            }

            var mirrorNodes = new Dictionary<int, int[]>();
            var pieces =
                plan._subdivision == null
                    ? TwistPositions.FindPieces(plan._vertices, mesh.triangles)
                    : Array.Empty<int[]>();

            foreach (var (_, boneIndex) in plan._hiddenSections)
            {
                mirrorNodes[boneIndex] = Nodes(firstNode);
                firstNode += TwistRig.SupportCount;
            }

            foreach (var side in plan._skinnedSides)
            {
                plan.Redistribute(
                    side,
                    arms[side],
                    supportNodes[side],
                    mirrorNodes,
                    pieces,
                    movableRoots
                );
            }

            return plan;
        }

        internal void Apply(Transform[][] supports)
        {
            var source = Renderer.sharedMesh;
            var bones = _bones.ToList();
            var bindposes = _bindposes.ToList();
            var before = SkinMatrices(bones, bindposes).ToArray();

            // Order must match the weight nodes from Create: supports, then mirrors.
            foreach (var side in _skinnedSides)
            {
                var lowerIndex = _lowerIndices[side];

                foreach (var support in supports[side])
                {
                    bindposes.Add(BindposeFrom(support, bones[lowerIndex], bindposes[lowerIndex]));
                    bones.Add(support);
                }
            }

            var used = ForearmWeights.UsedIndices(_weights);
            var mirrors = new List<Transform>();
            var renumbered = new Dictionary<int, int>();
            var node = bones.Count;

            foreach (var (side, boneIndex) in _hiddenSections)
            {
                var keptNodes = Enumerable.Range(node, TwistRig.SupportCount).Where(used.Contains);

                foreach (var keptNode in keptNodes)
                {
                    var mirror = TwistRig.Mirror(bones[boneIndex], supports[side][keptNode - node]);
                    renumbered[keptNode] = bones.Count;
                    bindposes.Add(BindposeFrom(mirror, bones[boneIndex], bindposes[boneIndex]));
                    bones.Add(mirror);
                    mirrors.Add(mirror);
                }

                node += TwistRig.SupportCount;
            }

            _weights = _weights
                .Select(weight => ForearmWeights.Rebind(weight, renumbered))
                .ToArray();
            MirrorCount = mirrors.Count;

            var after = before
                .Concat(SkinMatrices(bones.Skip(before.Length), bindposes.Skip(before.Length)))
                .ToArray();

            try
            {
                var drift = RestDrift(source.boneWeights, source.vertices, before, after);

                Require(
                    drift < MaxRestDrift,
                    "RestPoseDrift",
                    Renderer,
                    (drift * 1000).ToString("F5", CultureInfo.CurrentCulture)
                );
            }
            catch (ElbowFixerException)
            {
                foreach (var mirror in mirrors)
                {
                    UnityEngine.Object.DestroyImmediate(mirror.gameObject);
                }

                throw;
            }

            foreach (var (hiddenBone, upper) in _hiddenUpperCopies)
            {
                var copied = ElbowFixerUtility.CopiedBone(hiddenBone);
                hiddenBone
                    .GetComponentsInParent<Transform>(true)
                    .First(t => t.parent == copied)
                    .SetParent(upper, true);
            }

            var mesh = UnityEngine.Object.Instantiate(source);
            ObjectRegistry.RegisterReplacedObject(source, mesh);
            mesh.name = $"{source.name}_ElbowFixer";

            if (_subdivision == null)
            {
                mesh.vertices = _vertices;
                mesh.normals = _normals;
                mesh.tangents = _tangents;
                mesh.boneWeights = _weights;

                if (_restCorrections.Count > 0)
                {
                    mesh.ClearBlendShapes();
                    ForearmSubdivision.WriteBlendShapes(
                        source,
                        mesh,
                        _restCorrections,
                        Array.Empty<(int, int)>()
                    );
                }
            }
            else
            {
                _subdivision.Write(mesh, _weights, _restCorrections);
            }

            mesh.bindposes = bindposes.ToArray();

            Renderer.bones = bones.ToArray();
            Renderer.sharedMesh = mesh;
            Renderer.quality = SkinQuality.Bone4;
        }

        internal static int RigidHandVertexCount(
            SkinnedMeshRenderer renderer,
            Arm[] arms,
            bool includeHand
        )
        {
            if (MeshValidation.FindProblem(renderer) != null)
            {
                return 0;
            }

            var isHand = renderer
                .bones.Select(bone =>
                    bone != null
                    && arms.Any(arm =>
                        (includeHand || bone != arm.Hand) && bone.IsChildOf(arm.Hand)
                    )
                )
                .ToArray();

            return renderer.sharedMesh.boneWeights.Count(weight =>
                ForearmWeights
                    .Slots(weight)
                    .Where(slot => slot.Bone < isHand.Length && isHand[slot.Bone])
                    .Sum(slot => slot.Weight) >= ForearmWeights.RigidWeight
            );
        }

        internal static Matrix4x4 BindposeFrom(
            Transform bone,
            Transform reference,
            Matrix4x4 referenceBindpose
        ) => bone.worldToLocalMatrix * reference.localToWorldMatrix * referenceBindpose;

        private void Subdivide(Mesh mesh, Arm[] arms, Func<string, bool> isShapeAnimated)
        {
            var sources = Enumerable.Range(0, _lowerIndices.Length).Select(Sources).ToArray();

            _subdivision = new(mesh, _vertices, _normals, _tangents, _weights);
            _subdivision.Subdivide(
                MaxSubdivisionLevels,
                FindHiddenVertices(arms, isShapeAnimated),
                (first, firstWeight, second, secondWeight) =>
                {
                    for (var side = 0; side < sources.Length; side++)
                    {
                        if (
                            _lowerIndices[side] >= 0
                            && ForearmWeights.UsesAny(firstWeight, sources[side])
                            && ForearmWeights.UsesAny(secondWeight, sources[side])
                            && Mathf.Abs(_axes[side].Position(first) - _axes[side].Position(second))
                                > MaxRingSpacing
                        )
                        {
                            return true;
                        }
                    }

                    return false;
                }
            );
            var positions = _subdivision.Positions;

            if (positions.Length == mesh.vertexCount)
            {
                _subdivision = null;
                return;
            }

            AddedVertexCount = positions.Length - mesh.vertexCount;
            _vertices = positions;
            _weights = _subdivision.Weights;
        }

        // A blend shape that no animation changes keeps its weight in the build, so the forearm it
        // tucks under a sleeve never shows.
        private bool[] FindHiddenVertices(Arm[] arms, Func<string, bool> isShapeAnimated)
        {
            var mesh = Renderer.sharedMesh;
            var hidden = new bool[mesh.vertexCount];
            var fixedShapes = Enumerable
                .Range(0, mesh.blendShapeCount)
                .Where(shape =>
                    Renderer.GetBlendShapeWeight(shape) > 0
                    && !isShapeAnimated(mesh.GetBlendShapeName(shape))
                )
                .ToArray();

            if (fixedShapes.Length == 0)
            {
                return hidden;
            }

            var weights = fixedShapes.Select(Renderer.GetBlendShapeWeight).ToArray();
            var shown = Bake();
            Vector3[] unshaped;

            try
            {
                foreach (var shape in fixedShapes)
                {
                    Renderer.SetBlendShapeWeight(shape, 0);
                }

                unshaped = Bake();
            }
            finally
            {
                for (var i = 0; i < fixedShapes.Length; i++)
                {
                    Renderer.SetBlendShapeWeight(fixedShapes[i], weights[i]);
                }
            }

            foreach (
                var side in Enumerable.Range(0, arms.Length).Where(side => _lowerIndices[side] >= 0)
            )
            {
                var elbow = arms[side].Lower.position;
                var axis = arms[side].Hand.position - elbow;

                float Radius(Vector3 vertex) =>
                    Vector3.ProjectOnPlane(vertex - elbow, axis).magnitude;

                for (var v = 0; v < hidden.Length; v++)
                {
                    hidden[v] |= Radius(shown[v]) < MaxHiddenRadius * Radius(unshaped[v]);
                }
            }

            return hidden;

            Vector3[] Bake()
            {
                var baked = new Mesh();

                try
                {
                    Renderer.BakeMesh(baked, true);
                    var matrix = Renderer.transform.localToWorldMatrix;

                    return baked.vertices.Select(matrix.MultiplyPoint3x4).ToArray();
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(baked);
                }
            }
        }

        private static int[] Nodes(int first) =>
            Enumerable.Range(first, TwistRig.SupportCount).ToArray();

        private HashSet<int> Sources(int side) =>
            _hiddenSections
                .Where(section => section.Side == side)
                .Select(section => section.BoneIndex)
                .Append(_lowerIndices[side])
                .ToHashSet();

        private bool HasSourceWeight(int side)
        {
            var sources = Sources(side);

            return _weights.Any(weight => ForearmWeights.UsesAny(weight, sources));
        }

        private void ResolveLower(int side, Arm arm, Transform[] bones, Matrix4x4[] bindposes)
        {
            var lowerIndex = Array.IndexOf(bones, arm.Lower);

            if (lowerIndex < 0)
            {
                return;
            }

            Require(
                Array.LastIndexOf(bones, arm.Lower) == lowerIndex,
                "DuplicateLowerArm",
                Renderer,
                arm.Name
            );
            _lowerIndices[side] = lowerIndex;
            _axes[side] = new(bindposes[lowerIndex], arm.Hand.localPosition);

            Require(
                float.IsFinite(_axes[side].Length) && _axes[side].Length > 0,
                "InvalidBindpose",
                Renderer
            );
        }

        private void Redistribute(
            int side,
            Arm arm,
            int[] nodes,
            Dictionary<int, int[]> mirrorNodes,
            int[][] pieces,
            HashSet<Transform> movableRoots
        )
        {
            var sources = Sources(side);
            var twistPositions = new TwistPositions(
                arm,
                _axes[side],
                _bones,
                _vertices,
                _weights,
                sources,
                pieces,
                movableRoots
            );
            var sourceWeights = _weights
                .Select(weight => ForearmWeights.SourceWeight(weight, sources))
                .ToArray();

            for (var v = 0; v < _vertices.Length; v++)
            {
                if (sourceWeights[v] <= 0)
                {
                    continue;
                }

                // A hidden copy moves with the bone it copies until hidden, so giving it that
                // bone's weight keeps this vertex in step with the unhidden copy beside it.
                _weights[v] = MergeIntoHiddenCopies(_weights[v]);
            }

            var (positions, rigid, between) = twistPositions.Compute(_weights, sourceWeights);

            foreach (var pair in twistPositions.ChainNodes)
            {
                ChainNodes[pair.Key] = pair.Value;
            }

            for (var v = 0; v < _vertices.Length; v++)
            {
                var sourceWeight = sourceWeights[v];

                if (sourceWeight <= 0)
                {
                    continue;
                }

                var t = positions[v];

                if (
                    rigid[v]
                    || !ForearmWeights.TryRedistribute(
                        _weights[v],
                        sources,
                        sourceWeight,
                        nodes,
                        t,
                        out var weight
                    )
                )
                {
                    weight = between[v]
                        ? ForearmWeights.Between(_weights[v], sources, sourceWeight, nodes, t)
                        : ForearmWeights.Nearest(_weights[v], sources, sourceWeight, nodes, t);
                }

                var hidden = ForearmWeights
                    .Slots(_weights[v])
                    .Where(slot =>
                        slot.Weight > 0
                        && sources.Contains(slot.Bone)
                        && mirrorNodes.ContainsKey(slot.Bone)
                    )
                    .OrderByDescending(slot => slot.Weight)
                    .Select(slot => slot.Bone)
                    .Distinct()
                    .ToArray();

                // Any weight on a hidden bone or its mirror lets Modular Avatar hide the vertex, so
                // every hidden bone the vertex uses keeps some.
                // A small share barely changes the twist, so the unhidden copy beside it stays put.
                // Without a free slot, a node moves to the mirror instead.
                if (hidden.Length > 0)
                {
                    weight = ForearmWeights.KeepHidden(
                        weight,
                        hidden,
                        nodes,
                        hidden.Select(bone => mirrorNodes[bone]).ToArray()
                    );
                }

                _weights[v] = weight;
                RedistributedCount++;
            }
        }

        private BoneWeight MergeIntoHiddenCopies(BoneWeight weight)
        {
            var targets = new Dictionary<int, int>();

            foreach (
                var slot in ForearmWeights
                    .Slots(weight)
                    .Where(slot => slot.Weight > 0 && _hiddenCopies.ContainsKey(slot.Bone))
            )
            {
                targets.TryAdd(_hiddenCopies[slot.Bone], slot.Bone);
            }

            return ForearmWeights.Rebind(weight, targets);
        }

        private bool IsHiddenSectionOf(
            int side,
            Arm arm,
            Transform candidate,
            Func<Transform, bool> isAnimated
        )
        {
            if (
                _lowerIndices[side] < 0
                || candidate == null
                || !ElbowFixerUtility.IsHiddenBone(candidate)
            )
            {
                return false;
            }

            var copied = ElbowFixerUtility.CopiedBone(candidate);

            return copied == arm.Lower || FindRebind(arm, copied, isAnimated).ArmBone == arm.Lower;
        }

        // A plain bone on the LowerArm, such as a support bone missing its constraint, turns all
        // its vertices by one amount instead of spreading the twist.
        // An animated one, such as a bone scaled to hide a part, keeps its animation.
        private static (Transform ArmBone, Transform Blocker) FindRebind(
            Arm arm,
            Transform bone,
            Func<Transform, bool> isAnimated
        )
        {
            var rebind = arm.FindRebind(bone);

            return rebind == default && arm.IsPlainLowerChild(bone) && !isAnimated(bone)
                ? (arm.Lower, null)
                : rebind;
        }

        // The bones keep their constraints for other meshes.
        private (Transform[] Bones, Matrix4x4[] Bindposes) RebindExistingTwist(
            Transform[] bones,
            Matrix4x4[] bindposes,
            Arm[] arms,
            Func<Transform, bool> isAnimated
        )
        {
            var boneList = bones.ToList();
            var bindposeList = bindposes.ToList();
            var rebind = new Dictionary<int, int>();

            foreach (var bone in ForearmWeights.UsedBones(_weights, bones))
            {
                foreach (var arm in arms)
                {
                    var (armBone, blocker) = FindRebind(
                        arm,
                        ElbowFixerUtility.CopiedBone(bone),
                        isAnimated
                    );
                    Require(blocker == null, "MeshExistingTwist", Renderer, blocker);

                    if (armBone == null)
                    {
                        continue;
                    }

                    var isHiddenCopy = ElbowFixerUtility.IsHiddenBone(bone);

                    // Rebinding would cost the vertices their toggle, so the hidden bone itself
                    // moves to the UpperArm once the mesh is applied.
                    if (isHiddenCopy && armBone == arm.Upper)
                    {
                        _hiddenUpperCopies[bone] = arm.Upper;
                        continue;
                    }

                    // Mirrors need the LowerArm even when only the copy uses the bone it copies.
                    var armIndex = boneList.IndexOf(armBone);

                    if (armIndex < 0)
                    {
                        armIndex = boneList.Count;
                        boneList.Add(armBone);
                        bindposeList.Add(
                            BindposeFrom(armBone, bone, bindposes[Array.IndexOf(bones, bone)])
                        );
                    }

                    if (isHiddenCopy)
                    {
                        continue;
                    }

                    for (var i = 0; i < bones.Length; i++)
                    {
                        if (bones[i] == bone)
                        {
                            rebind[i] = armIndex;
                        }
                    }
                }
            }

            if (rebind.Count > 0)
            {
                var skin = SkinMatrices(boneList, bindposeList).ToArray();

                for (var v = 0; v < _weights.Length; v++)
                {
                    var rebound = ForearmWeights.Rebind(_weights[v], rebind);

                    if (rebound == _weights[v])
                    {
                        continue;
                    }

                    // A twist bone can rest away from its bindpose relative to the arm bone,
                    // so the vertex moves and turns to look the same in the rest pose.
                    var correction =
                        BlendedSkin(skin, rebound).inverse * BlendedSkin(skin, _weights[v]);
                    _restCorrections[v] = correction;
                    _vertices[v] = correction.MultiplyPoint3x4(_vertices[v]);

                    if (_normals.Length > 0)
                    {
                        _normals[v] = correction.MultiplyVector(_normals[v]).normalized;
                    }

                    if (_tangents.Length > 0)
                    {
                        Vector4 tangent = correction.MultiplyVector(_tangents[v]).normalized;
                        tangent.w = _tangents[v].w;
                        _tangents[v] = tangent;
                    }

                    _weights[v] = rebound;
                }
            }

            return (boneList.ToArray(), bindposeList.ToArray());
        }

        private static IEnumerable<Matrix4x4> SkinMatrices(
            IEnumerable<Transform> bones,
            IEnumerable<Matrix4x4> bindposes
        ) =>
            bones.Zip(
                bindposes,
                (bone, bindpose) =>
                    bone != null ? bone.localToWorldMatrix * bindpose : Matrix4x4.identity
            );

        private float RestDrift(
            BoneWeight[] oldWeights,
            Vector3[] oldVertices,
            Matrix4x4[] before,
            Matrix4x4[] after
        )
        {
            var drift = 0f;

            for (var i = 0; i < oldWeights.Length; i++)
            {
                if (oldWeights[i] == _weights[i] && oldVertices[i].Equals(_vertices[i]))
                {
                    continue;
                }

                var oldPosition = Skin(before, oldWeights[i], oldVertices[i]);
                var newPosition = Skin(after, _weights[i], _vertices[i]);
                var distance = Vector3.Distance(oldPosition, newPosition);
                Require(float.IsFinite(distance), "NonFiniteSkinning", Renderer);
                drift = Mathf.Max(drift, distance);
            }

            return drift;
        }

        private static Vector3 Skin(Matrix4x4[] matrices, BoneWeight weight, Vector3 vertex) =>
            BlendedSkin(matrices, weight).MultiplyPoint3x4(vertex);

        private static Matrix4x4 BlendedSkin(Matrix4x4[] matrices, BoneWeight weight)
        {
            var blended = new Matrix4x4();

            foreach (var slot in ForearmWeights.Slots(weight).Where(slot => slot.Weight > 0))
            {
                for (var i = 0; i < 16; i++)
                {
                    blended[i] += matrices[slot.Bone][i] * slot.Weight;
                }
            }

            return blended;
        }
    }
}
