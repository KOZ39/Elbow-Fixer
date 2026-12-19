using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace KOZ39.ElbowFixer
{
    internal sealed class TwistPositions
    {
        private const float MaxPieceSpan = 0.2f;
        private const float MaxRibbonGap = 0.005f;
        internal const float MaxAccessorySpan = 0.5f;

        internal readonly Dictionary<Transform, float> ChainNodes = new();
        private readonly Arm _arm;
        private readonly ForearmAxis _axis;
        private readonly Transform[] _bones;
        private readonly Vector3[] _vertices;
        private readonly int[][] _pieces;
        private readonly HashSet<int> _lowerChains;
        private readonly Dictionary<int, float> _physBoneTwists;
        private readonly float[] _rawPositions;
        private readonly bool _isSleeve;
        private readonly (int[] Piece, float Twist)[] _ribbons;

        internal TwistPositions(
            Arm arm,
            ForearmAxis axis,
            Transform[] bones,
            Vector3[] vertices,
            BoneWeight[] weights,
            HashSet<int> sources,
            int[][] pieces,
            HashSet<Transform> movableRoots
        )
        {
            _arm = arm;
            _axis = axis;
            _bones = bones;
            _vertices = vertices;
            _pieces = pieces;
            _lowerChains = Enumerable
                .Range(0, bones.Length)
                .Where(i => bones[i] != null && arm.IsLowerPhysBone(bones[i]))
                .ToHashSet();

            // A PhysBone chain under the LowerArm stays on it or moves onto the LowerArm node,
            // which turns nearly like it.
            _physBoneTwists = _lowerChains.ToDictionary(
                i => i,
                _ => TwistRig.LowerArmNode(arm) / TwistRig.LastNode
            );

            for (var i = 0; i < bones.Length; i++)
            {
                if (bones[i] == null)
                {
                    continue;
                }

                if (arm.IsUpperPhysBone(bones[i]))
                {
                    _physBoneTwists[i] = 0;
                }
                else if (arm.IsHandPhysBone(bones[i]))
                {
                    _physBoneTwists[i] = 1;
                }
            }

            _rawPositions = vertices.Select(axis.Position).ToArray();
            var forearm = _rawPositions
                .Where((_, v) => ForearmWeights.UsesAny(weights[v], sources))
                .ToArray();
            _isSleeve = forearm.Max() - forearm.Min() > MaxAccessorySpan;

            if (_isSleeve)
            {
                _ribbons = FindRibbons(weights, movableRoots);
            }
            else
            {
                _ribbons = Array.Empty<(int[] Piece, float Twist)>();
                HangAccessoryChains(weights, movableRoots);
            }
        }

        internal static int[][] FindPieces(Vector3[] vertices, int[] triangles)
        {
            var parent = Enumerable.Range(0, vertices.Length).ToArray();

            int Find(int v)
            {
                while (parent[v] != v)
                {
                    parent[v] = parent[parent[v]];
                    v = parent[v];
                }

                return v;
            }

            // Vertices split along UV or normal seams share a position.
            var byPosition = new Dictionary<Vector3, int>();

            for (var v = 0; v < vertices.Length; v++)
            {
                if (byPosition.TryGetValue(vertices[v], out var other))
                {
                    parent[Find(v)] = Find(other);
                }
                else
                {
                    byPosition[vertices[v]] = v;
                }
            }

            for (var i = 0; i < triangles.Length; i += 3)
            {
                parent[Find(triangles[i])] = Find(triangles[i + 1]);
                parent[Find(triangles[i + 1])] = Find(triangles[i + 2]);
            }

            return Enumerable
                .Range(0, vertices.Length)
                .GroupBy(Find)
                .Select(piece => piece.ToArray())
                .ToArray();
        }

        internal (float[] Positions, bool[] Rigid, bool[] Between) Compute(
            BoneWeight[] weights,
            float[] sourceWeights
        )
        {
            var positions = new float[_vertices.Length];

            for (var v = 0; v < _vertices.Length; v++)
            {
                var sourceWeight = sourceWeights[v];

                if (sourceWeight <= 0)
                {
                    continue;
                }

                var chains = ForearmWeights
                    .Slots(weights[v])
                    .Where(slot => slot.Weight > 0 && _physBoneTwists.ContainsKey(slot.Bone))
                    .ToArray();

                // A vertex mixed with a PhysBone chain takes the twist of the bone the chain hangs
                // on in that chain's share, or the two pull it toward the forearm axis.
                positions[v] =
                    (
                        _rawPositions[v] * sourceWeight
                        + chains.Sum(slot => slot.Weight * _physBoneTwists[slot.Bone])
                    ) / (sourceWeight + chains.Sum(slot => slot.Weight));
            }

            var rigid = new bool[_vertices.Length];

            // Spread over several nodes, a piece of a wrist accessory, such as a ribbon, bends out
            // of shape and apart from the pieces beside it.
            // A piece of a sleeve stays spread, or it lifts off the sleeve under it.
            foreach (var piece in _isSleeve ? Array.Empty<int[]>() : _pieces)
            {
                var members = piece.Where(v => sourceWeights[v] > 0).ToArray();

                if (members.Length == 0)
                {
                    continue;
                }

                var memberPositions = members.Select(v => _rawPositions[v]).ToArray();

                if (memberPositions.Max() - memberPositions.Min() > MaxPieceSpan)
                {
                    continue;
                }

                var mean = memberPositions.Average();

                foreach (var v in members)
                {
                    positions[v] = mean;
                    rigid[v] = true;
                }
            }

            var between = new bool[_vertices.Length];

            foreach (var (piece, twist) in _ribbons)
            {
                foreach (var v in piece.Where(v => sourceWeights[v] > 0))
                {
                    positions[v] = twist;
                    rigid[v] = true;
                    between[v] = true;
                }
            }

            return (positions, rigid, between);
        }

        // A wrist accessory's chain hangs on the twist bone at its root, beside its band, so a cuff
        // ruffle turns with the band instead of with the sleeve chains' node.
        private void HangAccessoryChains(BoneWeight[] weights, HashSet<Transform> movableRoots)
        {
            var used = ForearmWeights.UsedIndices(weights);

            foreach (var bone in _lowerChains.Where(used.Contains))
            {
                var root = _arm.HungAncestor(_bones[bone]);

                if (!movableRoots.Contains(root))
                {
                    continue;
                }

                ChainNodes[root] = TwistRig.NodeAt(_arm, _arm.HungPosition(root));
                _physBoneTwists[bone] = ChainNodes[root] / TwistRig.LastNode;
            }
        }

        // A ribbon hanging on a PhysBone chain apart from the sleeve fabric turns as one with the
        // twist bone its chain moves to, or it bends away from its knot.
        private (int[] Piece, float Twist)[] FindRibbons(
            BoneWeight[] weights,
            HashSet<Transform> movableRoots
        )
        {
            IEnumerable<int> Chains(int v) =>
                ForearmWeights
                    .Slots(weights[v])
                    .Where(slot => slot.Weight > 0 && _lowerChains.Contains(slot.Bone))
                    .Select(slot => slot.Bone);

            Transform Root(int bone) => _arm.HungAncestor(_bones[bone]);

            Transform[] Roots(IEnumerable<int> vertices) =>
                vertices.SelectMany(Chains).Select(Root).Distinct().ToArray();

            var hanging = _pieces.Where(piece => piece.All(v => Chains(v).Any())).ToArray();
            var singleRootPieces = hanging
                .Select(piece => (Piece: piece, Roots: Roots(piece)))
                .Where(candidate => candidate.Roots.Length == 1)
                .ToArray();
            var fabricRoots = Roots(
                    Enumerable
                        .Range(0, _vertices.Length)
                        .Where(v => ForearmWeights.UsesAny(weights[v], _lowerChains))
                        .Except(singleRootPieces.SelectMany(candidate => candidate.Piece))
                )
                .ToHashSet();
            var ribbons = singleRootPieces
                .Where(candidate =>
                    !fabricRoots.Contains(candidate.Roots[0])
                    && movableRoots.Contains(candidate.Roots[0])
                )
                .Select(candidate => (candidate.Piece, Root: candidate.Roots[0]))
                .ToArray();
            var gap = MaxRibbonGap * _axis.Length;

            // A knot between ribbon loops touches them without sharing a vertex and lies within the
            // bow, unlike a cuff band or button beside it.
            var knots = ribbons
                .GroupBy(ribbon => ribbon.Root)
                .SelectMany(bow =>
                {
                    var bounds = GeometryUtility.CalculateBounds(
                        bow.SelectMany(ribbon => ribbon.Piece).Select(v => _vertices[v]).ToArray(),
                        Matrix4x4.identity
                    );
                    bounds.Expand(2 * gap);

                    return _pieces
                        .Except(hanging)
                        .Where(piece =>
                            piece.All(v => bounds.Contains(_vertices[v]))
                            && bow.Any(ribbon =>
                                ribbon.Piece.Any(ribbonVertex =>
                                    piece.Any(v =>
                                        (_vertices[ribbonVertex] - _vertices[v]).magnitude <= gap
                                    )
                                )
                            )
                        )
                        .Select(piece => (Piece: piece, Root: bow.Key));
                })
                .ToArray();

            foreach (var root in ribbons.Select(ribbon => ribbon.Root).Distinct())
            {
                var knotVertices = knots
                    .Where(knot => knot.Root == root)
                    .SelectMany(knot => knot.Piece)
                    .ToArray();

                // A bow a whole node off the sleeve under its knot turns ahead of or behind the
                // sleeve and sinks into it on one side.
                ChainNodes[root] =
                    knotVertices.Length > 0
                        ? Mathf.Clamp(
                            Mathf.Round(
                                knotVertices.Average(v => _rawPositions[v]) * TwistRig.LastNode * 2
                            ) / 2,
                            1,
                            TwistRig.LastNode
                        )
                        : TwistRig.NodeAt(_arm, _arm.HungPosition(root));
            }

            foreach (var bone in _lowerChains.Where(bone => ChainNodes.ContainsKey(Root(bone))))
            {
                _physBoneTwists[bone] = ChainNodes[Root(bone)] / TwistRig.LastNode;
            }

            return ribbons
                .Concat(knots)
                .Select(ribbon => (ribbon.Piece, ChainNodes[ribbon.Root] / TwistRig.LastNode))
                .ToArray();
        }
    }
}
