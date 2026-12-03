// Test-only: net8.0 System.Net.Http also defines HttpRequestOptions, so pin the unqualified
// name to Emby's type exactly as the netstandard2.1 plugin build resolves it.
global using HttpRequestOptions = MediaBrowser.Common.Net.HttpRequestOptions;
