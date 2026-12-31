# Emby 服务端程序集（不纳入版本库）

Emby 插件的程序集版本必须与服务器**完全一致**，否则 Emby 拒绝加载
（`LoaderException: Could not load file or assembly 'MediaBrowser.Model, Version=public-ip-xxx'`）。

做法：从运行中的 Emby 容器里取出以下 DLL，放到本目录：

    docker cp emby:/system/MediaBrowser.Model.dll   lib/emby/
    docker cp emby:/system/MediaBrowser.Controller.dll lib/emby/
    docker cp emby:/system/MediaBrowser.Common.dll  lib/emby/
    docker cp emby:/system/Emby.Naming.dll          lib/emby/
    docker cp emby:/system/Emby.Media.Model.dll     lib/emby/
    docker cp emby:/system/Emby.Web.GenericEdit.dll lib/emby/

csproj 会自动检测本目录；该目录不存在时**不会**回退到 NuGet SDK 包，请先把上述服务端 DLL 放进 `lib/emby/`。DLL 属 Emby 专有组件，**不要提交**（`.gitignore` 已排除 `lib/emby/*.dll`）。

## 编译

    dotnet build StrmAssistant/StrmAssistant.csproj -c Release

产物为 `StrmAssistant/bin/Release/netstandard2.1/StrmAssistantLite.dll`。

注意：本目录只影响**主插件**的编译；`tests/StrmAssistant.Verification` 通过 shim 独立编译，不依赖这些 DLL。
