using StrmAssistant.Properties;

namespace StrmAssistant.Common
{
    /// <summary>
    /// Resolves a resource string in the culture the plugin is configured for. Every task name,
    /// description and category goes through here so the culture is picked in one place only.
    /// </summary>
    public static class LocalizedText
    {
        /// <summary>
        /// Returns the localized text of <paramref name="key"/>, or null when the key is unknown.
        /// </summary>
        public static string Get(string key)
        {
            return Resources.ResourceManager.GetString(key, Plugin.Instance.DefaultUICulture);
        }
    }
}
