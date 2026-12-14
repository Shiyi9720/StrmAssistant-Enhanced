using System;
using System.IO;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// The web services of the plugin depend on the Emby server assemblies, so they cannot be
    /// linked into this project. These checks read the service sources instead and pin the
    /// security relevant wiring: every administrator only endpoint calls the shared guard, the
    /// guard runs before the first side effect and the old fail-open patterns are gone.
    ///
    /// When the sources are not next to the binary (a published copy without the repository)
    /// the group is skipped instead of failing.
    /// </summary>
    internal static class ServiceGuardContractTests
    {
        public static void Run(TestRunner runner)
        {
            var root = FindRepositoryRoot();

            if (root is null)
            {
                runner.Skip("service guard contract", "the plugin sources are not available");
                return;
            }

            var serviceDir = Path.Combine(root, "StrmAssistant", "Web", "Service");

            if (!Directory.Exists(serviceDir))
            {
                runner.Skip("service guard contract", "the plugin sources are not available");
                return;
            }

            DashboardGuard(runner, serviceDir);
            TaskGuard(runner, serviceDir);
            PluginTaskListGuard(runner, serviceDir);
            LibraryGuard(runner, serviceDir);
            SplitGuardOrder(runner, serviceDir);
            FavoriteGuard(runner, serviceDir);
            NoFailOpenLeft(runner, serviceDir);
            ShortcutMenuGuard(runner, root);
        }

        private static void DashboardGuard(TestRunner runner, string serviceDir)
        {
            runner.Section("S1. The dashboard read endpoint is administrator only");

            var source = ReadFile(Path.Combine(serviceDir, "DashboardService.cs"));

            runner.Check("the dashboard read endpoint calls the guard",
                source.Contains("RequireAdministrator(\"Dashboard\""));

            runner.Check("the dashboard cancel endpoint calls the guard",
                source.Contains("RequireAdministrator(\"DashboardCancel\""));

            var guard = source.IndexOf("RequireAdministrator(\"Dashboard\"", StringComparison.Ordinal);
            var statistics = source.IndexOf("response.Memory = ReadMemory();", StringComparison.Ordinal);

            runner.Check("the guard runs before the statistics are collected",
                guard >= 0 && statistics >= 0 && guard < statistics);

            runner.Check("a refused request carries a message",
                source.Contains("Message = Refuse(\"Dashboard\", decision)"));
        }

        private static void TaskGuard(TestRunner runner, string serviceDir)
        {
            runner.Section("S2. The search index rebuild endpoint is administrator only");

            var source = ReadFile(Path.Combine(serviceDir, "TaskService.cs"));

            runner.Check("the rebuild endpoint calls the guard",
                source.Contains("RequireAdministrator(\"RebuildSearchIndex\""));

            var guard = source.IndexOf("RequireAdministrator(\"RebuildSearchIndex\"", StringComparison.Ordinal);
            var queue = source.IndexOf("QueueScheduledTask", StringComparison.Ordinal);

            runner.Check("the guard runs before the task is queued",
                guard >= 0 && queue >= 0 && guard < queue);
        }

        private static void PluginTaskListGuard(TestRunner runner, string serviceDir)
        {
            runner.Section("S3. The plugin task list is administrator only");

            var source = ReadFile(Path.Combine(serviceDir, "TaskService.cs"));

            runner.Check("the task list endpoint calls the guard",
                source.Contains("RequireAdministrator(\"PluginTasks\""));

            runner.Check("the task list endpoint uses the shared gate",
                source.Contains("AdminOnlyGate.Evaluate(decision)"));

            var guard = source.IndexOf("RequireAdministrator(\"PluginTasks\"", StringComparison.Ordinal);
            var gate = source.IndexOf("AdminOnlyGate.Evaluate(decision)", StringComparison.Ordinal);
            var read = source.IndexOf("_taskManager.ScheduledTasks", StringComparison.Ordinal);

            runner.Check("the guard runs before the tasks are read",
                guard >= 0 && read >= 0 && guard < read);

            runner.Check("the gate runs before the tasks are read",
                gate >= 0 && read >= 0 && gate < read);

            runner.Check("a refused request carries a message",
                source.Contains("Message = Refuse(\"PluginTasks\""));

            runner.Check("a refused request returns no task",
                source.Contains("new PluginTasksResponse { Message = Refuse(\"PluginTasks\""));

            var response = ReadFile(Path.Combine(Path.GetDirectoryName(serviceDir), "Api",
                "GetPluginTasks.cs"));

            runner.Check("the response has a message field",
                response.Contains("public string Message { get; set; }"));

            runner.Check("the response has a task list field",
                response.Contains("public List<PluginTaskInfo> Tasks { get; set; }"));
        }

        private static void LibraryGuard(TestRunner runner, string serviceDir)
        {
            runner.Section("S4. The delete endpoint is administrator only and has no side effect");

            var source = ReadFile(Path.Combine(serviceDir, "LibraryService.cs"));

            runner.Check("the delete endpoint calls the guard",
                source.Contains("RequireAdministrator(\"DeleteVersion\""));

            var guard = source.IndexOf("RequireAdministrator(\"DeleteVersion\"", StringComparison.Ordinal);
            var deleteFiles = source.IndexOf("TryDeleteFiles(deleteItem)", StringComparison.Ordinal);
            var deleteItems = source.IndexOf("_itemRepository.DeleteItems", StringComparison.Ordinal);

            runner.Check("the guard runs before the first file is deleted",
                guard >= 0 && deleteFiles >= 0 && guard < deleteFiles);

            runner.Check("the guard runs before the item is deleted",
                guard >= 0 && deleteItems >= 0 && guard < deleteItems);

            runner.Check("the split endpoint calls the guard",
                source.Contains("RequireAdministrator(\"SplitMultiVersion\""));

            var splitGuard = source.IndexOf("RequireAdministrator(\"SplitMultiVersion\"", StringComparison.Ordinal);
            var splitItems = source.IndexOf("_libraryManager.SplitItems", StringComparison.Ordinal);

            runner.Check("the guard runs before the library is changed",
                splitGuard >= 0 && splitItems >= 0 && splitGuard < splitItems);

            runner.Check("a delete without an identity is refused",
                source.Contains("if (user is null) return false;"));
        }

        private static void SplitGuardOrder(TestRunner runner, string serviceDir)
        {
            runner.Section("S5. The split endpoint does not leak the state of the feature");

            var source = ReadFile(Path.Combine(serviceDir, "LibraryService.cs"));

            runner.Check("the split endpoint calls the guard",
                source.Contains("RequireAdministrator(\"SplitMultiVersion\""));

            runner.Check("the split endpoint reads the feature state through the gate",
                source.Contains("AdminOnlyGate.Evaluate(decision,"));

            runner.Check("the feature state is read through a lazy probe",
                source.Contains("ExperienceEnhanceOptions?.MergeMultiVersion == true"));

            var guard = source.IndexOf("RequireAdministrator(\"SplitMultiVersion\"", StringComparison.Ordinal);
            var gate = source.IndexOf("AdminOnlyGate.Evaluate(decision,", StringComparison.Ordinal);
            var feature = source.IndexOf("ExperienceEnhanceOptions?.MergeMultiVersion == true",
                StringComparison.Ordinal);

            runner.Check("the guard runs before the feature state is read",
                guard >= 0 && feature >= 0 && guard < feature);

            runner.Check("the gate runs before the feature state is read",
                gate >= 0 && feature >= 0 && gate < feature);

            var disabled = source.IndexOf("未启用拆分多版本。", StringComparison.Ordinal);

            runner.Check("the refusal runs before the feature message",
                guard >= 0 && disabled >= 0 && guard < disabled);

            runner.Check("the gate refusal is checked before the feature message",
                gate >= 0 && disabled >= 0 && gate < disabled);

            runner.Check("a refused request carries the shared refusal message",
                source.Contains("Refuse(\"SplitMultiVersion\", AdminOnlyGate.ToDecision(gate))"));

            runner.Check("the administrator still gets the feature message",
                source.Contains("gate == AdminOnlyGate.Outcome.FeatureDisabled"));

            var splitItems = source.IndexOf("_libraryManager.SplitItems", StringComparison.Ordinal);

            runner.Check("the gate runs before the library is changed",
                gate >= 0 && splitItems >= 0 && gate < splitItems);
        }

        private static void FavoriteGuard(TestRunner runner, string serviceDir)
        {
            runner.Section("S6. The favorite endpoint acts on the request identity");

            var source = ReadFile(Path.Combine(serviceDir, "VersionFavoriteService.cs"));

            runner.Check("the requested user id is checked against the request identity",
                source.Contains("RequestAuthorization.ResolveUserScope"));

            runner.Check("the requested user id is never used to select an account",
                !source.Contains("GetUserForRequest(userId)"));

            runner.Check("the identity comes from the request",
                source.Contains("TryResolveCurrentUser(\"MarkFavorite\""));
        }

        private static void NoFailOpenLeft(TestRunner runner, string serviceDir)
        {
            runner.Section("S7. No service lets a request through without an identity");

            var files = Directory.GetFiles(serviceDir, "*.cs");
            var failOpen = 0;
            var offenders = string.Empty;

            foreach (var file in files)
            {
                var source = ReadFile(file);

                if (!source.Contains("user != null && !user.Policy.IsAdministrator")) continue;

                failOpen++;
                offenders += Path.GetFileName(file) + " ";
            }

            runner.Check("the fail-open pattern is gone", failOpen == 0, offenders.Trim());
        }

        private static void ShortcutMenuGuard(TestRunner runner, string root)
        {
            runner.Section("S8. The delete version shortcut is administrator only");

            var source = ReadFile(Path.Combine(root, "StrmAssistant", "Web", "Helper",
                "ShortcutMenuHelper.cs"));

            var delver = source.IndexOf("id: 'delver_'", StringComparison.Ordinal);

            if (delver < 0)
            {
                runner.Check("the delete version shortcut exists", false);
                return;
            }

            var admin = source.LastIndexOf("options.user && options.user.Policy.IsAdministrator", delver,
                StringComparison.Ordinal);

            var mediaSources = source.LastIndexOf("MediaSources.length > 1", delver, StringComparison.Ordinal);

            runner.Check("the delete version shortcut asks for an administrator",
                admin >= 0 && mediaSources >= 0 && admin > mediaSources);
        }

        private static string ReadFile(string path)
        {
            return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        }

        private static string FindRepositoryRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);

            while (directory != null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "StrmAssistant.sln")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }

            return null;
        }
    }
}
