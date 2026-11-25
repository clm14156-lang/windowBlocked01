#define ServiceDirectory "{commonpf64}\FocusApp Service"
#define ProductDeploymentKey "SOFTWARE\FocusTime\Deployments\{{9ED4ACF8-F19E-4DFD-863D-38E7CA3DEA62}"
#ifndef ClientFileCount
  #define ClientFileCount 0
#endif

#ifdef ProductionSigning
  #ifdef UnsignedTestBuild
    #error Select exactly one FocusTime build type.
  #endif
#else
  #ifndef UnsignedTestBuild
    #error Select either ProductionSigning or UnsignedTestBuild through Publish-Installer.ps1.
  #endif
#endif

[Setup]
AppId={{9ED4ACF8-F19E-4DFD-863D-38E7CA3DEA62}
AppName=专注时光
AppVersion={#AppReleaseVersion}
AppVerName=专注时光 {#AppReleaseVersion}
DefaultDirName={commonpf64}\FocusApp
DefaultGroupName=专注时光
SetupIconFile={#AppIcon}
UninstallDisplayIcon={app}\FocusTime.ico
UninstallFilesDir={#ServiceDirectory}
UninstallLogMode=overwrite
PrivilegesRequired=admin
SetupArchitecture=x64
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
; GetDpiForWindow and the bundled .NET runtime require Windows 10 1607 or later.
MinVersion=10.0.14393
SetupMutex=Global\FocusApp.Setup
UsePreviousAppDir=yes
DisableWelcomePage=no
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
DisableFinishedPage=no
DisableStartupPrompt=yes
AllowUNCPath=no
AllowNetworkDrive=no
RedirectionGuard=yes
CloseApplications=no
RestartApplications=no
SetupLogging=yes
UninstallLogging=yes
WizardStyle=modern light hidebevels
WizardSizePercent=100,100
WizardKeepAspectRatio=no
OutputDir={#DistributionDir}
#ifdef UnsignedTestBuild
OutputBaseFilename=FocusTime-Setup-{#AppReleaseVersion}-win-x64-unsigned-test
#else
OutputBaseFilename=FocusTime-Setup-{#AppReleaseVersion}-win-x64
#endif
#ifdef ProductionSigning
SignedUninstaller=yes
SignTool=FocusTimeRelease
#endif
Compression=lzma2
SolidCompression=yes
MergeDuplicateFiles=yes

[Languages]
Name: "zhcn"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Messages]
WindowsVersionNotSupported=安装需要 64 位 x64 的 Windows 10（2016 年更新或之后的版本）或 Windows 11。请检查 Windows 版本和系统类型。

[Files]
Source: "{#AppLogo}"; DestName: "FocusTimeLogo.png"; Flags: dontcopy
Source: "{#InstallerHelpersDir}\InstallerLifecycle.ps1"; Flags: dontcopy
Source: "{#InstallerHelpersDir}\FocusAppInstallDirectory.ps1"; Flags: dontcopy
Source: "{#PayloadDir}\FocusTime.InstallManifest.txt"; DestName: "FocusTime.ClientFiles.txt"; Flags: dontcopy
Source: "{#RegisterServiceScript}"; Flags: dontcopy
#include PayloadFileEntries
Source: "{#InstallerHelpersDir}\InstallerLifecycle.ps1"; DestDir: "{#ServiceDirectory}"; Flags: ignoreversion
Source: "{#InstallerHelpersDir}\FocusAppInstallDirectory.ps1"; DestDir: "{#ServiceDirectory}"; Flags: ignoreversion
Source: "{#InstallerHelpersDir}\Launch-FocusApp.ps1"; DestDir: "{#ServiceDirectory}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\专注时光"; Filename: "{app}\FocusApp.Agent.exe"; Parameters: "--open"; WorkingDir: "{app}"; IconFilename: "{app}\FocusTime.ico"; BeforeInstall: ShowStartMenuProgress
Name: "{autodesktop}\专注时光"; Filename: "{app}\FocusApp.Agent.exe"; Parameters: "--open"; WorkingDir: "{app}"; IconFilename: "{app}\FocusTime.ico"; BeforeInstall: ShowDesktopProgress

[Registry]
Root: HKLM64; Subkey: "{#ProductDeploymentKey}"; ValueType: string; ValueName: "ClientLocation"; ValueData: "{code:UserClientLocation}"; Flags: uninsdeletekey; Check: IsUserClientMode
Root: HKLM64; Subkey: "{#ProductDeploymentKey}"; ValueType: string; ValueName: "ClientVolume"; ValueData: "{code:UserClientVolume}"; Check: IsUserClientMode

[Code]
#include "includes\DirectoryHandles.iss"
#include "includes\DiskSpace.iss"
#include "includes\WizardControls.iss"
#include "includes\WizardFrame.iss"
#include "includes\Wizard.iss"
#include "includes\Lifecycle.iss"
