; 仅验证共享展示页。独立 AppId，不创建应用目录、快捷方式、卸载项或用户配置。
; 用 ISCC --output-dir=<测试目录> 编译，分别运行 /LANG=chinesesimplified、
; /LANG=english 和 /VERYSILENT，指定 /LOG 并检查退出码和 Showcase check passed。
#define ShowcaseDirectory AddBackslash(SourcePath) + ".."
[Setup]
AppId=MCUStudioX.ShowcaseCheck
AppName=MCU StudioX
AppVersion=Test
OutputBaseFilename=ShowcaseCheck
PrivilegesRequired=lowest
SetupArchitecture=x64
ArchitecturesAllowed=x64os
CreateAppDir=no
Uninstallable=no
CreateUninstallRegKey=no
DisableReadyPage=yes
DisableWelcomePage=yes
DisableFinishedPage=yes
DisableStartupPrompt=yes
ShowLanguageDialog=no
WizardStyle=modern
WizardResizable=yes
WizardSizePercent=138,132
SolidCompression=yes

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

#include AddBackslash(ShowcaseDirectory) + "Showcase.iss"

[Files]
Source: "..\install-info-light.txt"; DestDir: "{tmp}"; Flags: ignoreversion; BeforeInstall: CheckShowcase

[Code]
var
  Checked: Boolean;

procedure InitializeWizard;
begin
  if not WizardSilent then PostMessage(WizardForm.NextButton.Handle, $F5, 0, 0);
end;

procedure RequireState(Ok: Boolean; Description: String);
begin
  if not Ok then RaiseException('Showcase check failed: ' + Description);
end;

procedure CheckShowcase;
var
  I: Integer;
begin
  if WizardSilent then begin
    RequireState((SxBanner = nil) and (SxTimer = 0) and
      not FileExists(ExpandConstant('{tmp}\sx-tools.png')), 'silent mode');
  end else begin
    RequireState(SxActive and (SxTimer <> 0), 'initialization');
    for I := 0 to 5 do begin
      RequireState(SxActive and (SxCurrent = I) and not SxBanner.Bitmap.Empty, 'slide '+IntToStr(I));
      SxAnimate(3600);
      SxNext.OnClick(SxNext);
    end;
    RequireState(SxActive and (SxCurrent = 0), 'wrap');
    SxPrevious.OnClick(SxPrevious);
    if SxPlaying then SxPause.OnClick(SxPause);
    SxStarted := SxTick - SxInterval;
    SxTimerProc(0, 0, SxTimer, 0);
    RequireState((SxCurrent = 5) and not SxPlaying, 'pause');
    WizardForm.Width := WizardForm.Width + ScaleX(60);
    SxTimerProc(0, 0, SxTimer, 0);
    RequireState(SxActive and (SxBanner.Width = WizardForm.ProgressGauge.Width), 'layout');
    SxPause.OnClick(SxPause);
    SxStarted := SxTick - SxInterval;
    SxTimerProc(0, 0, SxTimer, 0);
    RequireState(SxPlaying and (SxCurrent = 0), 'resume');
    { 只在此测试进程模拟图片缺失，进度条和取消操作仍归安装器管理。 }
    SxScenes[1].Name := 'unavailable';
    SxNext.OnClick(SxNext);
    RequireState(not SxActive and (SxTimer = 0) and not SxBanner.Visible and
      (WizardForm.ProgressGauge.Top = SxOldProgress) and
      (WizardForm.StatusLabel.Top = SxOldStatus) and
      (WizardForm.FilenameLabel.Top = SxOldFile), 'fallback');
  end;
  Checked := True;
  Log('Showcase check passed: ' + ActiveLanguage);
end;

function GetCustomSetupExitCode: Integer;
begin
  if Checked then Result := 0 else Result := 1;
end;
