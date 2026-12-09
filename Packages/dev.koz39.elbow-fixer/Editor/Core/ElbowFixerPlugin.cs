using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using UnityEngine;

[assembly: ExportsPlugin(typeof(global::KOZ39.ElbowFixer.ElbowFixerPlugin))]

namespace KOZ39.ElbowFixer
{
    internal class ElbowFixerPlugin : Plugin<ElbowFixerPlugin>
    {
        public override string DisplayName => ElbowFixerPackageInfo.DisplayName;
        public override string QualifiedName => ElbowFixerPackageInfo.Name;

        protected override void Configure()
        {
            // Before Modular Avatar moves objects, so the fixer used matches the inspector,
            // and before NDMF removes EditorOnly objects, so EditorOnly meshes can be reported.
            InPhase(BuildPhase.Resolving)
                .BeforePlugin("nadena.dev.modular-avatar")
                .Run($"{ElbowFixerPackageInfo.DisplayName} (Resolve)", Resolve)
                .BeforePass("nadena.dev.ndmf.system.RemoveEditorOnly");

            // Sleeves merged by Modular Avatar must already use the avatar's forearm bones,
            // and Avatar Optimizer must see the final meshes.
            // Moved objects keep their animations only while AnimatorServicesContext remaps paths,
            // and the build reads Modular Avatar's merged clips from it.
            InPhase(BuildPhase.Transforming)
                .AfterPlugin("nadena.dev.modular-avatar")
                .BeforePlugin("com.anatawa12.avatar-optimizer")
                .WithRequiredExtension(
                    typeof(AnimatorServicesContext),
                    sequence => sequence.Run($"{ElbowFixerPackageInfo.DisplayName} (Build)", Build)
                );
        }

        private static void Resolve(BuildContext context)
        {
            var avatarRoot = context.AvatarRootObject;
            var (primaryFixer, fixers) = ElbowFixerUtility.FindFixers(avatarRoot);

            if (primaryFixer != null)
            {
                var (meshes, skipped) = TargetMeshes.Select(avatarRoot, primaryFixer);
                var state = context.GetState<ElbowFixerState>();
                state.SubdivideForearm = primaryFixer.subdivideForearm;
                state.Meshes = meshes
                    .Select(mesh => (mesh, mesh.name, ObjectRegistry.GetReference(mesh)))
                    .ToArray();

                foreach (var (mesh, problem) in skipped)
                {
                    Report(
                        ErrorSeverity.NonFatal,
                        "errors." + problem,
                        mesh.name,
                        ObjectRegistry.GetReference(mesh)
                    );
                }

                foreach (
                    var mesh in TargetMeshes
                        .Find(avatarRoot)
                        .Targets.Except(primaryFixer.targetMeshes)
                )
                {
                    Report(
                        ErrorSeverity.NonFatal,
                        "errors.MeshNotInTargets",
                        mesh.name,
                        ObjectRegistry.GetReference(mesh)
                    );
                }

                if (meshes.Length == 0)
                {
                    Report(
                        ErrorSeverity.NonFatal,
                        "errors.NoMeshes",
                        ObjectRegistry.GetReference(primaryFixer)
                    );
                }
            }

            foreach (var fixer in fixers)
            {
                Object.DestroyImmediate(fixer);
            }
        }

        private static void Build(BuildContext context)
        {
            var state = context.GetState<ElbowFixerState>();
            var targets = state.Meshes;

            if (targets == null)
            {
                return;
            }

            foreach (var (_, name, reference) in targets.Where(target => target.Mesh == null))
            {
                Report(ErrorSeverity.NonFatal, "errors.MeshRemoved", name, reference);
            }

            var meshes = targets
                .Select(target => target.Mesh)
                .Where(mesh => mesh != null)
                .ToArray();

            if (meshes.Length == 0)
            {
                return;
            }

            try
            {
                var report = ElbowFixerBuilder.Build(
                    context.AvatarRootObject,
                    meshes,
                    state.SubdivideForearm,
                    context.Extension<AnimatorServicesContext>(),
                    e => Report(ErrorSeverity.NonFatal, e)
                );

                if (report != null)
                {
                    Debug.Log(
                        $"{ElbowFixerPackageInfo.LogPrefix} {report}",
                        context.AvatarRootObject
                    );
                }
            }
            catch (ElbowFixerException e)
            {
                Report(ErrorSeverity.Error, e);
            }
        }

        // NDMF links ObjectReference arguments; appended last, they leave placeholders unchanged.
        private static void Report(ErrorSeverity severity, string key, params object[] arguments) =>
            ErrorReport.ReportError(ElbowFixerLocalization.Localizer, severity, key, arguments);

        private static void Report(ErrorSeverity severity, ElbowFixerException e) =>
            Report(severity, e.Key, e.Arguments.Append(e.Context).ToArray());

        private class ElbowFixerState
        {
            public (SkinnedMeshRenderer Mesh, string Name, ObjectReference Reference)[] Meshes;
            public bool SubdivideForearm;
        }
    }
}
