using MediaBrowser.Controller.Api;
using MediaBrowser.Model.Tasks;
using StrmAssistant.Common;
using StrmAssistant.Web.Api;
using System;
using System.Linq;

namespace StrmAssistant.Web.Service
{
    public class TaskService : AuthorizedApiService
    {
        private const string RebuildSearchIndexKey = "RebuildSearchIndexTask";

        private readonly ITaskManager _taskManager;

        public TaskService(ITaskManager taskManager)
        {
            _taskManager = taskManager;
        }

        public object Get(GetPluginTasks request)
        {
            // Administrator only. The check runs before the scheduled tasks are read, so a
            // refused request never sees a task and never leaks the list of the plugin's
            // tasks to a plain user.
            var decision = RequireAdministrator("PluginTasks", out _);

            var gate = AdminOnlyGate.Evaluate(decision);

            if (!AdminOnlyGate.IsAllowed(gate))
            {
                return new PluginTasksResponse { Message = Refuse("PluginTasks", AdminOnlyGate.ToDecision(gate)) };
            }

            var pluginAssembly = typeof(Plugin).Assembly;

            var tasks = _taskManager.ScheduledTasks
                .Where(i => i.ScheduledTask != null &&
                            i.ScheduledTask.GetType().Assembly == pluginAssembly)
                .Select(i => new PluginTaskInfo
                {
                    Id = i.Id,
                    Key = i.ScheduledTask.Key,
                    Name = i.Name,
                    Category = i.Category,
                    State = i.State.ToString(),
                    IsRunning = i.State == TaskState.Running,
                    Progress = i.CurrentProgress
                })
                .OrderByDescending(i => i.IsRunning)
                .ThenBy(i => i.Name)
                .ToList();

            return new PluginTasksResponse { Tasks = tasks };
        }

        public object Post(RebuildSearchIndex request)
        {
            var decision = RequireAdministrator("RebuildSearchIndex", out _);

            if (decision != RequestAuthorization.AccessDecision.Allowed)
            {
                return new RebuildSearchIndexResponse { Message = Refuse("RebuildSearchIndex", decision) };
            }

            if (!Plugin.Instance.GetPluginOptions().SearchOptions.EnableChineseSearch)
            {
                Plugin.Instance.Logger.Info("SearchIndexRebuild - Chinese search is disabled");
                return new RebuildSearchIndexResponse { Message = "中文搜索未启用。" };
            }

            var worker = _taskManager.ScheduledTasks
                .FirstOrDefault(i => i.ScheduledTask != null && i.ScheduledTask.Key == RebuildSearchIndexKey);

            if (worker is null)
            {
                Plugin.Instance.Logger.Info("SearchIndexRebuild - Task not found, building directly");

                var searchIndexService = Plugin.SearchIndexService;

                if (searchIndexService is null)
                {
                    Plugin.Instance.Logger.Warn("SearchIndexRebuild - SearchIndexService is not ready");
                    return new RebuildSearchIndexResponse { Message = "搜索索引服务尚未就绪。" };
                }

                // Fire-and-forget must not swallow the build failure: observe it here so the
                // error is logged instead of disappearing into an unobserved task.
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        searchIndexService.BuildAsync(null, System.Threading.CancellationToken.None)
                            .GetAwaiter().GetResult();
                    }
                    catch (Exception e)
                    {
                        Plugin.Instance.Logger.ErrorException("SearchIndexRebuild - Direct build failed", e);
                    }
                });

                return new RebuildSearchIndexResponse { Queued = true, TaskName = "Rebuild Search Index" };
            }

            try
            {
                _taskManager.QueueScheduledTask(worker.ScheduledTask, new TaskOptions());
                Plugin.Instance.Logger.Info("SearchIndexRebuild - Queued " + worker.Name);
            }
            catch (Exception e)
            {
                Plugin.Instance.Logger.Info("SearchIndexRebuild - Failed to queue: " + e.Message);
                return new RebuildSearchIndexResponse { Message = "排队失败：" + e.Message };
            }

            return new RebuildSearchIndexResponse { Queued = true, TaskName = worker.Name };
        }
    }
}
