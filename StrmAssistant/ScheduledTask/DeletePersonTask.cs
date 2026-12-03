using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using StrmAssistant.Common;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.ScheduledTask
{
    /// <summary>
    /// Drops every person row the library knows about. Emby rebuilds the people it still needs
    /// from the item metadata, so this task only removes the leftovers of previous runs.
    /// </summary>
    public class DeletePersonTask : ScheduledTaskBase
    {
        private const string PersonItemType = "Person";

        private readonly ILibraryManager _libraryManager;

        public DeletePersonTask(ILibraryManager libraryManager)
        {
            _libraryManager = libraryManager;
        }

        public override string Key => "DeletePersonTask";

        public override string Name => "Delete Persons";

        public override bool IsHidden => !Plugin.Instance.DebugMode;

        public override bool IsEnabled => Plugin.Instance.DebugMode;

        public override string Description => LocalizedText.Get("DeletePersonTask_Description_Deletes_all_persons");

        public override async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            Logger?.Info("DeletePerson - Scheduled Task Execute");

            await Task.Yield();

            if (WasCancelled(cancellationToken))
            {
                Logger?.Info("DeletePerson - Scheduled Task Cancelled");
                return;
            }

            var persons = LoadAllPersons();

            Logger?.Info("DeletePerson - Number of Persons: " + persons.Length);

            if (WasCancelled(cancellationToken))
            {
                Logger?.Info("DeletePerson - Scheduled Task Cancelled");
                return;
            }

            _libraryManager.DeleteItems(persons.Select(person => person.InternalId).ToArray());

            progress.Report(100.0);
            Logger?.Info("DeletePerson - Scheduled Task Complete");
        }

        private static bool WasCancelled(CancellationToken cancellationToken) => cancellationToken.IsCancellationRequested;

        private BaseItem[] LoadAllPersons()
        {
            var query = new InternalItemsQuery { IncludeItemTypes = new[] { PersonItemType } };
            return _libraryManager.GetItemList(query);
        }
    }
}
