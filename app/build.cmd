@echo off
setlocal EnableDelayedExpansion
pushd "%~dp0"
set "IRIS_FRAMEWORK=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
set "IRIS_BRAND_RESOURCES="
for %%B in (Discord Steam ChatGPT AppleMusic Spotify OBS GitHub VSCode Git) do (
    if exist "Assets\Logos\%%B.png" set "IRIS_BRAND_RESOURCES=!IRIS_BRAND_RESOURCES! /resource:Assets\Logos\%%B.png,Iris.Logos.%%B.png"
)
"%IRIS_FRAMEWORK%\csc.exe" /nologo /target:winexe /optimize+ /platform:x64 /win32icon:"Iris.ico" /out:"Iris.exe" %IRIS_BRAND_RESOURCES% /reference:"%IRIS_FRAMEWORK%\System.Web.dll" /reference:"%IRIS_FRAMEWORK%\System.Security.dll" /reference:"%WINDIR%\System32\WinMetadata\Windows.Media.winmd" /reference:"%IRIS_FRAMEWORK%\System.Numerics.dll" /reference:"%IRIS_FRAMEWORK%\System.Runtime.WindowsRuntime.dll" /reference:"%WINDIR%\Microsoft.NET\assembly\GAC_MSIL\System.Runtime\v4.0_4.0.0.0__b03f5f7f11d50a3a\System.Runtime.dll" /reference:"%WINDIR%\Microsoft.NET\assembly\GAC_MSIL\System.Numerics.Vectors\v4.0_4.0.0.0__b03f5f7f11d50a3a\System.Numerics.Vectors.dll" /reference:"%WINDIR%\System32\WinMetadata\Windows.UI.winmd" /reference:"%WINDIR%\System32\WinMetadata\Windows.Foundation.winmd" /reference:"%WINDIR%\System32\WinMetadata\Windows.Graphics.winmd" /reference:"%WINDIR%\System32\WinMetadata\Windows.System.winmd" /reference:"%IRIS_FRAMEWORK%\System.dll" /reference:"%IRIS_FRAMEWORK%\System.Core.dll" /reference:"%IRIS_FRAMEWORK%\System.Net.Http.dll" /reference:"%IRIS_FRAMEWORK%\System.Xaml.dll" /reference:"%IRIS_FRAMEWORK%\System.Web.Extensions.dll" /reference:"%IRIS_FRAMEWORK%\System.Drawing.dll" /reference:"%IRIS_FRAMEWORK%\System.Windows.Forms.dll" /reference:"%IRIS_FRAMEWORK%\WPF\WindowsBase.dll" /reference:"%IRIS_FRAMEWORK%\WPF\PresentationCore.dll" /reference:"%IRIS_FRAMEWORK%\WPF\PresentationFramework.dll" /reference:"%IRIS_FRAMEWORK%\WPF\UIAutomationClient.dll" /reference:"%IRIS_FRAMEWORK%\WPF\UIAutomationTypes.dll" /resource:"source\English.tsv",Iris.English "source\IrisLanguage.cs" "source\LanguageSettings.cs" "source\ReleaseQa.cs" "source\FileSearch.cs" "source\SearchIndex.cs" "source\SearchUI.cs" "source\SearchQa.cs" "source\Iris.cs" "source\MediaServices.cs" "source\PlayerMotion.cs" "source\PlayerUI.cs" "source\TimerUI.cs" "source\MediaInteraction.cs" "source\LyricsLookup.cs" "source\AppleMusicSeek.cs" "source\AppMotion.cs" "source\SettingsMotion.cs" "source\AppMotionQa.cs" "source\AudioSessions.cs" "source\NativeIcons.cs" "source\MixerUI.cs" "source\ShelfFeedback.cs" "source\FeatureQa014.cs" "source\MixerFlow.cs" "source\SystemVolumeObserver.cs" "source\FeatureQa0141.cs" "source\MixerScroll.cs" "source\MixerScrollQa.cs" "source\MixerEdgeFade.cs" "source\MixerEdgeQa.cs" "source\MuteUI.cs" "source\IrisQa.cs" /reference:"%IRIS_FRAMEWORK%\System.IO.Compression.dll" "source\ReleaseVersion.cs" "source\IrisUpdates.cs" "source\UpdateUI.cs" "source\AssemblyInfo.cs" "source\GlassBackdrop.cs" "source\DesignUI.cs" "source\DesignQa.cs" "source\GameSuggestions.cs" "source\GamingMetrics.cs" "source\InstalledGameCatalog.cs" "source\GamingService.cs" "source\GamingUI.cs" "source\GamingQa.cs" "source\Appearance.cs" "source\MonitorSelection.cs" "source\CursorAvoidance.cs" "source\AppearanceQa.cs" "source\Addons.cs" "source\AddonRegistry.cs" "source\AddonPhase4Registry.cs" "source\AddonConnections.cs" "source\AddonIntegrationHost.cs" "source\AddonObs.cs" "source\AddonSpotify.cs" "source\AddonPhase4UI.cs" "source\AddonPhase4Qa.cs" "source\DownloadStatus.cs" "source\SteamDownloads.cs" "source\SteamLibrary.cs" "source\SteamLibraryUI.cs" "source\SteamPickerQa.cs" "source\DownloadUI.cs" "source\DownloadSetup.cs" "source\DownloadSetupQa.cs" "source\DownloadQa.cs" "source\ActionIconPaths.g.cs" "source\ActionIcons.cs" "source\AddonIconUI.cs" "source\AddonIconQa.cs" "source\AddonEngine.cs" "source\AddonCoreQa.cs" "source\AddonPlatform.cs" "source\AddonManagement.cs" "source\AddonModuleQa.cs" "source\AddonRunner.cs" "source\AddonUI.cs" "source\AddonEditor.cs" "source\AddonQa.cs" "source\DiscordControl.cs" "source\DiscordClient.cs" "source\DiscordUI.cs" "source\DiscordQa.cs" "source\DiscordNative.cs" "source\ShelfCapacity.cs" "source\AddonReorder.cs" "source\DiscordTextNavigation.cs" "source\DiscordCachedIcons.cs" "source\DiscordNavigationCatalog.cs" "source\DiscordTreeUI.cs" "source\NavigationQa.cs" "source\BrowserDownloadSqlite.cs" "source\BrowserFileActivity.cs" "source\NativeBrowserDownloads.cs" "source\SteamProgressCounter.cs" "source\ChromeDownloadCounter.cs" "source\SteamProgressClient.cs" "source\NativeDownloadQa.cs" "source\PreferencesStore.cs" "source\DataLocation.cs" "source\DataUI.cs" "source\StabilityQa.cs" "source\WindowsStartup.cs" "source\Startup.cs" "source\StartupQa.cs"
if errorlevel 1 (
  popd
  exit /b 1
)
"%IRIS_FRAMEWORK%\csc.exe" /nologo /target:winexe /optimize+ /platform:x64 /out:"Iris.SearchHost.exe" /reference:"%IRIS_FRAMEWORK%\System.Core.dll" /reference:"%IRIS_FRAMEWORK%\System.Drawing.dll" /reference:"%IRIS_FRAMEWORK%\System.Web.dll" /reference:"%IRIS_FRAMEWORK%\System.Web.Extensions.dll" /reference:"%IRIS_FRAMEWORK%\System.Runtime.WindowsRuntime.dll" /reference:"%WINDIR%\Microsoft.NET\assembly\GAC_MSIL\System.Runtime\v4.0_4.0.0.0__b03f5f7f11d50a3a\System.Runtime.dll" /reference:"%WINDIR%\System32\WinMetadata\Windows.AI.winmd" /reference:"%WINDIR%\System32\WinMetadata\Windows.Foundation.winmd" "source\SearchHost.cs"
if errorlevel 1 (
  popd
  exit /b 1
)
"%IRIS_FRAMEWORK%\csc.exe" /nologo /target:winexe /optimize+ /platform:x64 /out:"Iris.FpsHost.exe" /reference:"%IRIS_FRAMEWORK%\System.dll" /reference:"%IRIS_FRAMEWORK%\System.Core.dll" "source\FpsHost.cs"
if errorlevel 1 (
  popd
  exit /b 1
)
"%IRIS_FRAMEWORK%\csc.exe" /nologo /target:exe /optimize+ /platform:x64 /out:"Iris.DownloadHost.exe" /reference:"%IRIS_FRAMEWORK%\System.dll" /reference:"%IRIS_FRAMEWORK%\System.Core.dll" /reference:"%IRIS_FRAMEWORK%\System.Web.Extensions.dll" "source\DownloadHost.cs"
if errorlevel 1 (
  popd
  exit /b 1
)
"%IRIS_FRAMEWORK%\csc.exe" /nologo /target:exe /optimize+ /platform:x64 /out:"Iris.DiscordHost.exe" /reference:"%IRIS_FRAMEWORK%\System.dll" /reference:"%IRIS_FRAMEWORK%\System.Core.dll" /reference:"%IRIS_FRAMEWORK%\System.Web.Extensions.dll" /reference:"%IRIS_FRAMEWORK%\WPF\WindowsBase.dll" /reference:"%IRIS_FRAMEWORK%\WPF\UIAutomationClient.dll" /reference:"%IRIS_FRAMEWORK%\WPF\UIAutomationTypes.dll" "source\DiscordControl.cs" "source\DiscordNative.cs" "source\DiscordTextNavigation.cs" /resource:"source\English.tsv",Iris.English "source\IrisLanguage.cs" "source\DiscordHost.cs"
if errorlevel 1 (
  popd
  exit /b 1
)
"%IRIS_FRAMEWORK%\csc.exe" /nologo /target:exe /optimize+ /platform:x64 /out:"Iris.SteamProgressHost.exe" /reference:"%IRIS_FRAMEWORK%\System.dll" /reference:"%IRIS_FRAMEWORK%\System.Core.dll" /reference:"%IRIS_FRAMEWORK%\System.Web.Extensions.dll" /reference:"%IRIS_FRAMEWORK%\WPF\WindowsBase.dll" /reference:"%IRIS_FRAMEWORK%\WPF\UIAutomationClient.dll" /reference:"%IRIS_FRAMEWORK%\WPF\UIAutomationTypes.dll" "source\SteamProgressCounter.cs" "source\ChromeDownloadCounter.cs" "source\SteamProgressHost.cs" "source\ChromeDownloadView.cs" "source\ChromeDownloadMsaa.cs" /reference:"%IRIS_FRAMEWORK%\Accessibility.dll"
if errorlevel 1 (exit /b 1)
echo Iris.exe, Iris.FpsHost.exe, Iris.DownloadHost.exe und Iris.DiscordHost.exe were built.
popd
