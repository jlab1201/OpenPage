; OpenPage installer (Inno Setup 6). Built by build-release.ps1, or by hand:
;   ISCC.exe /DAppVersion=1.7.1 /DSourceExe=..\dist\OpenPage.exe /DOutputDir=..\dist installer\OpenPage.iss
;
; Installs for all users to Program Files (one UAC prompt; /CURRENTUSER installs to %LOCALAPPDATA%\Programs instead).
; The installer writes an OpenPage.installed marker next to the exe, so the app keeps its data in %LOCALAPPDATA%\OpenPage
; (Services/AppSettings.cs) in both modes (a per-user install folder is writable and would otherwise count as portable). Registers
; OpenPage for .docx/.docm/.dotx/.pdf/.rtf (Open with, Default apps). Windows 10/11 only lets the user pick defaults, so
; Finish opens Settings on OpenPage's page when it isn't the default for .docx or .pdf yet.
; The wizard is a compact two-page layout (options, finish; see [Code]). Wizard text is kept short; the Help button
; carries the explanations. installer\logo.png comes from tools\make-installer-images.ps1.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef SourceExe
  #define SourceExe "..\dist\OpenPage.exe"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

[Setup]
AppId={{6E0C3B7A-4F2D-4C59-9B8E-0A51D7C2E4F1}
AppName=OpenPage
AppVersion={#AppVersion}
AppVerName=OpenPage {#AppVersion}
AppPublisher=OpenPage contributors
AppPublisherURL=https://github.com/jlab1201/OpenPage
AppSupportURL=https://github.com/jlab1201/OpenPage/issues
AppUpdatesURL=https://github.com/jlab1201/OpenPage/releases
VersionInfoVersion={#AppVersion}
VersionInfoCompany=OpenPage contributors
VersionInfoCopyright=(c) 2026 OpenPage contributors
VersionInfoProductName=OpenPage
VersionInfoDescription=OpenPage Setup
LicenseFile=..\LICENSE.txt
DefaultDirName={autopf}\OpenPage
DefaultGroupName=OpenPage
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
DisableWelcomePage=yes
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
WizardStyle=modern dynamic windows11 hidebevels
WizardSizePercent=100
WizardImageFile=logo.png
WizardImageFileDynamicDark=logo.png
WizardSmallImageFile=logo.png
WizardSmallImageFileDynamicDark=logo.png
SetupIconFile=..\Assets\app.ico
UninstallDisplayIcon={app}\OpenPage.exe
UninstallDisplayName=OpenPage
ChangesAssociations=yes
CloseApplications=yes
RestartApplications=no
OutputDir={#OutputDir}
OutputBaseFilename=OpenPage-{#AppVersion}-setup
Compression=lzma2/max
SolidCompression=yes

[Messages]
SetupWindowTitle=OpenPage Setup
WizardSelectTasks=Install OpenPage
SelectTasksDesc=
SelectTasksLabel2=
WizardInstalling=Installing OpenPage
InstallingLabel=
WizardPreparing=Installing OpenPage
PreparingDesc=
FinishedHeadingLabel=OpenPage is ready
FinishedLabelNoIcons=
FinishedLabel=
ClickFinish=
ConfirmUninstall=Remove OpenPage? Your documents are not touched.
UninstalledAll=OpenPage was removed from this computer. Your documents were not touched.

[Tasks]
Name: "defaults"; Description: "Make OpenPage the default for documents and PDFs"
Name: "desktopicon"; Description: "Desktop shortcut"; Flags: unchecked

[Files]
Source: "{#SourceExe}"; DestDir: "{app}"; DestName: "OpenPage.exe"; Flags: ignoreversion
Source: "..\LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\ACCEPTABLE_USE.md"; DestDir: "{app}"; Flags: ignoreversion

[UninstallDelete]
Type: files; Name: "{app}\OpenPage.installed"

[Icons]
Name: "{autoprograms}\OpenPage"; Filename: "{app}\OpenPage.exe"
Name: "{autodesktop}\OpenPage"; Filename: "{app}\OpenPage.exe"; Tasks: desktopicon

[Registry]
; File types (ProgIDs)
Root: HKA; Subkey: "Software\Classes\OpenPage.Document"; ValueType: string; ValueData: "Document"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\OpenPage.Document\DefaultIcon"; ValueType: string; ValueData: """{app}\OpenPage.exe"",0"
Root: HKA; Subkey: "Software\Classes\OpenPage.Document\shell\open\command"; ValueType: string; ValueData: """{app}\OpenPage.exe"" ""%1"""
Root: HKA; Subkey: "Software\Classes\OpenPage.PDF"; ValueType: string; ValueData: "PDF Document"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\OpenPage.PDF\DefaultIcon"; ValueType: string; ValueData: """{app}\OpenPage.exe"",0"
Root: HKA; Subkey: "Software\Classes\OpenPage.PDF\shell\open\command"; ValueType: string; ValueData: """{app}\OpenPage.exe"" ""%1"""
Root: HKA; Subkey: "Software\Classes\OpenPage.RichText"; ValueType: string; ValueData: "Rich Text Document"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\OpenPage.RichText\DefaultIcon"; ValueType: string; ValueData: """{app}\OpenPage.exe"",0"
Root: HKA; Subkey: "Software\Classes\OpenPage.RichText\shell\open\command"; ValueType: string; ValueData: """{app}\OpenPage.exe"" ""%1"""
; "Open with" entries
Root: HKA; Subkey: "Software\Classes\.docx\OpenWithProgids"; ValueType: string; ValueName: "OpenPage.Document"; ValueData: ""; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\.docm\OpenWithProgids"; ValueType: string; ValueName: "OpenPage.Document"; ValueData: ""; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\.dotx\OpenWithProgids"; ValueType: string; ValueName: "OpenPage.Document"; ValueData: ""; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\.pdf\OpenWithProgids"; ValueType: string; ValueName: "OpenPage.PDF"; ValueData: ""; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\.rtf\OpenWithProgids"; ValueType: string; ValueName: "OpenPage.RichText"; ValueData: ""; Flags: uninsdeletevalue
; With no handler at all for a type yet, OpenPage becomes its handler right away
Root: HKA; Subkey: "Software\Classes\.docx"; ValueType: string; ValueData: "OpenPage.Document"; Flags: uninsdeletevalue; Check: NoHandler('.docx')
Root: HKA; Subkey: "Software\Classes\.pdf"; ValueType: string; ValueData: "OpenPage.PDF"; Flags: uninsdeletevalue; Check: NoHandler('.pdf')
; Application entry (Open with list, friendly name)
Root: HKA; Subkey: "Software\Classes\Applications\OpenPage.exe"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "OpenPage"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\Applications\OpenPage.exe\shell\open\command"; ValueType: string; ValueData: """{app}\OpenPage.exe"" ""%1"""
Root: HKA; Subkey: "Software\Classes\Applications\OpenPage.exe\SupportedTypes"; ValueType: string; ValueName: ".docx"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\OpenPage.exe\SupportedTypes"; ValueType: string; ValueName: ".docm"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\OpenPage.exe\SupportedTypes"; ValueType: string; ValueName: ".dotx"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\OpenPage.exe\SupportedTypes"; ValueType: string; ValueName: ".pdf"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\OpenPage.exe\SupportedTypes"; ValueType: string; ValueName: ".rtf"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\OpenPage.exe\SupportedTypes"; ValueType: string; ValueName: ".txt"; ValueData: ""
; Default apps (Settings > Apps > Default apps > OpenPage)
Root: HKA; Subkey: "Software\OpenPage"; Flags: uninsdeletekeyifempty
Root: HKA; Subkey: "Software\OpenPage\Capabilities"; ValueType: string; ValueName: "ApplicationName"; ValueData: "OpenPage"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\OpenPage\Capabilities"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "Documents and PDFs"
Root: HKA; Subkey: "Software\OpenPage\Capabilities"; ValueType: string; ValueName: "ApplicationIcon"; ValueData: """{app}\OpenPage.exe"",0"
Root: HKA; Subkey: "Software\OpenPage\Capabilities\FileAssociations"; ValueType: string; ValueName: ".docx"; ValueData: "OpenPage.Document"
Root: HKA; Subkey: "Software\OpenPage\Capabilities\FileAssociations"; ValueType: string; ValueName: ".docm"; ValueData: "OpenPage.Document"
Root: HKA; Subkey: "Software\OpenPage\Capabilities\FileAssociations"; ValueType: string; ValueName: ".dotx"; ValueData: "OpenPage.Document"
Root: HKA; Subkey: "Software\OpenPage\Capabilities\FileAssociations"; ValueType: string; ValueName: ".pdf"; ValueData: "OpenPage.PDF"
Root: HKA; Subkey: "Software\OpenPage\Capabilities\FileAssociations"; ValueType: string; ValueName: ".rtf"; ValueData: "OpenPage.RichText"
Root: HKA; Subkey: "Software\RegisteredApplications"; ValueType: string; ValueName: "OpenPage"; ValueData: "Software\OpenPage\Capabilities"; Flags: uninsdeletevalue
; Start > Run "OpenPage"
Root: HKA; Subkey: "Software\Microsoft\Windows\CurrentVersion\App Paths\OpenPage.exe"; ValueType: string; ValueData: "{app}\OpenPage.exe"; Flags: uninsdeletekey

[Run]
Filename: "{app}\OpenPage.exe"; Description: "Open the app"; Flags: postinstall nowait skipifsilent runasoriginaluser

[Code]
var
  HelpButton: TNewButton;

// True when Windows has no handler for the extension yet (no Office, no other viewer)
function NoHandler(Ext: String): Boolean;
var
  Value: String;
begin
  Result := not RegQueryStringValue(HKCR, Ext, '', Value) or (Trim(Value) = '');
end;

// The ProgID the user picked in "Open with > Always" or Default apps, if any
function UserChoice(Ext: String): String;
begin
  if not RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\' + Ext + '\UserChoice', 'ProgId', Result) then
    Result := '';
end;

function IsDefaultAlready(): Boolean;
var
  Doc, Pdf: String;
begin
  Doc := UserChoice('.docx');
  Pdf := UserChoice('.pdf');
  Result := ((Doc = 'OpenPage.Document') or ((Doc = '') and NoHandler('.docx'))) and
            ((Pdf = 'OpenPage.PDF') or ((Pdf = '') and NoHandler('.pdf')));
end;

procedure HelpClick(Sender: TObject);
var
  S: String;
begin
  case WizardForm.CurPageID of
    wpSelectTasks:
      S := 'Default apps' + #13#10 +
           'Windows asks you to confirm this yourself. After you click Finish, Settings opens on OpenPage''s page: ' +
           'click "Set default" (or pick OpenPage for .docx and .pdf).' + #13#10#13#10 +
           'Leave it unchecked to keep your current apps. OpenPage still shows up in "Open with".' + #13#10#13#10 +
           'Where it goes' + #13#10 +
           ExpandConstant('{app}') + #13#10 +
           'Your settings are kept per user, in ' + ExpandConstant('{localappdata}') + '\OpenPage.';
    wpFinished:
      S := 'Find OpenPage in the Start menu.' + #13#10#13#10 +
           'To change default apps later: Settings > Apps > Default apps > OpenPage.' + #13#10#13#10 +
           'To remove it: Settings > Apps > Installed apps > OpenPage. Your documents are never removed. ' +
           'The uninstaller asks whether to also remove your settings and recovery files.';
  else
    S := 'OpenPage needs no account and no internet connection.';
  end;
  MsgBox(S, mbInformation, MB_OK);
end;

// A smaller window than Inno's default, with the finish page reduced to logo, heading and the "Open the app" box
procedure CompactLayout();
var
  Gap: Integer;
begin
  with WizardForm do
  begin
    ClientWidth := ClientWidth - ScaleX(80);
    ClientHeight := ClientHeight - ScaleY(160);

    // Options page: the task list moves up into the empty description label's place
    Gap := TasksList.Top - SelectTasksLabel.Top;
    SelectTasksLabel.Visible := False;
    TasksList.Top := TasksList.Top - Gap;
    TasksList.Height := TasksList.Height + Gap;

    // Finish page: small logo, heading and checkbox in one left-aligned column
    WizardBitmapImage2.Anchors := [akLeft, akTop];
    WizardBitmapImage2.SetBounds(ScaleX(28), ScaleY(20), ScaleX(48), ScaleY(48));
    FinishedHeadingLabel.Anchors := [akLeft, akTop];
    FinishedHeadingLabel.WordWrap := False;
    FinishedHeadingLabel.Alignment := taLeftJustify;
    FinishedHeadingLabel.SetBounds(ScaleX(28), ScaleY(80), FinishedPage.ClientWidth - ScaleX(56), ScaleY(28));
    FinishedLabel.Visible := False;
  end;
end;

// Inno places the "Open the app" box and the buttons when the finish page appears, so these follow it
procedure CompactFinishPage();
begin
  with WizardForm do
  begin
    RunList.SetBounds(ScaleX(28), ScaleY(116), FinishedPage.ClientWidth - ScaleX(56), RunList.Height);
    NextButton.Left := CancelButton.Left;
  end;
end;

procedure InitializeWizard();
begin
  CompactLayout();

  // Help sits at the bottom left, matching the Cancel button
  HelpButton := TNewButton.Create(WizardForm);
  HelpButton.Parent := WizardForm;
  HelpButton.Caption := 'Help';
  HelpButton.Width := WizardForm.CancelButton.Width;
  HelpButton.Height := WizardForm.CancelButton.Height;
  HelpButton.Top := WizardForm.CancelButton.Top;
  HelpButton.Left := WizardForm.ClientWidth - WizardForm.CancelButton.Left - WizardForm.CancelButton.Width;
  HelpButton.Anchors := [akLeft, akBottom];
  HelpButton.OnClick := @HelpClick;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  HelpButton.Visible := CurPageID <> wpInstalling;
  if CurPageID = wpSelectTasks then
    WizardForm.NextButton.Caption := SetupMessage(msgButtonInstall)
  else if CurPageID = wpFinished then
  begin
    WizardForm.NextButton.Caption := 'Finish';
    CompactFinishPage();
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ErrorCode: Integer;
  Page: String;
begin
  // marker read by AppData.Resolve: installed copies keep their data in %LOCALAPPDATA%\OpenPage, never next to the exe
  if CurStep = ssPostInstall then
    SaveStringToFile(ExpandConstant('{app}\OpenPage.installed'), 'Installed copy: settings and recovery files are kept in %LOCALAPPDATA%\OpenPage.' + #13#10, False);
  // Windows doesn't let apps make themselves the default, so open Settings on OpenPage's own page for the user to confirm
  if (CurStep = ssDone) and not WizardSilent() and WizardIsTaskSelected('defaults') and not IsDefaultAlready() then
  begin
    if IsAdminInstallMode() then Page := 'ms-settings:defaultapps?registeredAppMachine=OpenPage'
    else Page := 'ms-settings:defaultapps?registeredAppUser=OpenPage';
    ShellExecAsOriginalUser('open', Page, '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
  end;
end;

// Settings and recovery files live in %LOCALAPPDATA%\OpenPage (per user). Documents are never touched.
// An all-users (admin) uninstall runs elevated, possibly as another account than the one that used OpenPage, so {localappdata}
// would be the wrong profile: it deletes no per-user data there. Each user removes %LOCALAPPDATA%\OpenPage by hand if wanted.
// Only a /CURRENTUSER install (not elevated) offers to remove its own settings and recovery files.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir, Msg: String;
begin
  if (CurUninstallStep = usPostUninstall) and not UninstallSilent() and not IsAdminInstallMode() then
  begin
    DataDir := ExpandConstant('{localappdata}') + '\OpenPage';
    if DirExists(DataDir) then
    begin
      Msg := 'Also remove your OpenPage settings and recovery files?' + #13#10#13#10 +
             'Your documents are never removed.';
      if MsgBox(Msg, mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DelTree(DataDir, True, True, True);
    end;
  end;
end;
