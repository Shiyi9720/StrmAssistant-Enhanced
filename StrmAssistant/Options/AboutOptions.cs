using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Elements.List;
using MediaBrowser.Model.LocalizationAttributes;
using StrmAssistant.Properties;
using System.ComponentModel;

namespace StrmAssistant.Options
{
    /// <summary>
    /// The "about" section of the plugin configuration. The version rows and the two links are
    /// filled in by <see cref="Plugin"/> when the options page is built; the three hidden
    /// switches are set outside the generic editor (debug start-up and update-check auth).
    /// </summary>
    /// <remarks>
    /// The hidden switches keep their own backing fields: the generic editor never shows them,
    /// so they are read and written by the plugin itself only.
    /// </remarks>
    public sealed class AboutOptions : EditableOptionsBase
    {
        private bool _debugMode;
        private string _githubToken = string.Empty;
        private string _githubProxy = string.Empty;

        [DisplayNameL("AboutOptions_EditorTitle_About", typeof(Resources))]
        public override string EditorTitle => Resources.AboutOptions_EditorTitle_About;

        /// <summary>Rows shown on the page: the running version hash and the repo/wiki links.</summary>
        public GenericItemList VersionInfoList { get; set; } = new GenericItemList();

        /// <summary>
        /// One-shot debug flag. It is read on start-up and cleared immediately, so enabling it
        /// gives the next server start a verbose logger rather than a permanent setting.
        /// </summary>
        [Browsable(false)]
        public bool DebugMode
        {
            get => _debugMode;
            set => _debugMode = value;
        }

        /// <summary>Optional GitHub token for the update check, used when the API rate-limits us.</summary>
        [Browsable(false)]
        public string GitHubToken
        {
            get => _githubToken;
            set => _githubToken = value;
        }

        /// <summary>Optional proxy prefix for the GitHub update request.</summary>
        [Browsable(false)]
        public string GitHubProxy
        {
            get => _githubProxy;
            set => _githubProxy = value;
        }
    }
}
