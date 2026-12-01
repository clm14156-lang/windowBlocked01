const
  AgreementCaption = '我已阅读并同意';
  LaunchCaption = '启动专注时光';

var
  HomePanel, BrandPanel, AgreementPanel, PathPanel, InstallingPanel, FinishedPanel: TPanel;
  DirectoryEdit: TNewEdit;
  AgreementCheck, LaunchCheck, HomePrimary, DonePrimary, CloseButton, PathToggle, BrowseDirectory: TBitmapButton;
  FreeSpaceLabel, RequiredSpaceLabel, ProgressStatus, PercentLabel: TNewStaticText;
  ProgressBar, DirectoryBorder: TBitmapImage;
  Navigating, ClientCopyStarted, PathExpanded: Boolean;
  DefaultInstallDirectory, LogoPath: String;
  ServiceWorkDone: Int64;
  StagingBytesDone, StagingBytesTotal, StagingSectionBytes, StagingSectionTotal: Int64;
  StagingSectionDone, StagingSectionCount: Integer;
  StagingSectionName: String;
  LastPercent: Integer;

function SelectInstallDirectory(const Selected: String): Boolean; forward;
function PreviousUserClientLocation: String; forward;
procedure ExtractLifecycle; forward;
procedure RequestInstallCancel; forward;

procedure GoNext(Sender: TObject);
begin
  if Navigating then Exit;
  Navigating := True;
  try
    WizardForm.NextButton.OnClick(WizardForm.NextButton);
  finally
    Navigating := False;
  end;
end;

procedure FitPathRow;
var
  FieldLeft, FieldWidth, BrowseWidth: Integer;
begin
  FieldLeft := Dip(70);
  BrowseWidth := Dip(84);
  FieldWidth := PathPanel.ClientWidth - FieldLeft - Dip(12) - BrowseWidth;
  DirectoryBorder.SetBounds(FieldLeft, Dip(20), FieldWidth, Dip(32));
  DirectoryBorder.Bitmap.Width := FieldWidth;
  DirectoryBorder.Bitmap.Height := Dip(32);
  FillCanvas(DirectoryBorder.Bitmap.Canvas, FieldWidth, Dip(32));
  DrawRounded(DirectoryBorder.Bitmap.Canvas, 0, 0, FieldWidth, Dip(32), 6, clWhite, BorderColor);
  DirectoryEdit.SetBounds(FieldLeft + Dip(10), Dip(26), FieldWidth - Dip(20), Dip(20));
  BrowseDirectory.SetBounds(PathPanel.ClientWidth - BrowseWidth, Dip(20), BrowseWidth, Dip(32));
  RenderButton(ButtonIndex(BrowseDirectory));
end;

procedure SetHomeHeight;
begin
  if PathExpanded then ResizeWizard(ExpandedWindowHeight)
  else ResizeWizard(WindowHeight);
end;

procedure ApplyWizardDpiLayout;
begin
  if HomePanel <> nil then
  begin
    HomePanel.SetBounds(0, Dip(HeaderHeight), Dip(WindowWidth), Dip(ExpandedWindowHeight - HeaderHeight));
    FitPathRow;
  end;
end;

procedure TogglePath(Sender: TObject);
begin
  if Navigating then Exit;
  BeginWizardUpdate;
  try
    PathExpanded := not PathExpanded;
    PathToggle.Tag := Ord(PathExpanded);
    RenderButton(ButtonIndex(PathToggle));
    PathPanel.Visible := PathExpanded;
    SetHomeHeight;
  finally
    EndWizardUpdate;
  end;
end;

procedure ShowAgreementPlaceholder(Sender: TObject);
begin
  MsgBox(TBitmapButton(Sender).Caption + '内容暂未提供。此入口为占位。', mbInformation, MB_OK);
end;

procedure ToggleCheck(Sender: TObject);
var
  Button: TBitmapButton;
begin
  Button := TBitmapButton(Sender);
  Button.Tag := 1 - Button.Tag;
  if Button = AgreementCheck then
  begin
    PaintCheck(Button, AgreementCaption, SecondaryColor);
    HomePrimary.Enabled := Button.Tag = 1;
  end
  else PaintCheck(Button, LaunchCaption, TitleColor);
end;

procedure UpdateDiskSpace(Sender: TObject);
var
  Drive: String;
  Available, Total: Int64;
begin
  Drive := InstallDrive(DirectoryEdit.Text);
  RequiredSpaceLabel.Caption := '所需空间：' + FormatRequiredSpace(RequiredOnDrive(Drive, Drive));
  FreeSpaceLabel.Caption := '可用空间：—';
  if (Drive <> '') and GetSpaceOnDisk64(Drive, Available, Total) then
    FreeSpaceLabel.Caption := '可用空间：' + FormatAvailableSpace(Available);
end;

procedure ChooseDirectory(Sender: TObject);
var
  Directory: String;
begin
  if Navigating then Exit;
  Directory := DirectoryEdit.Text;
  if BrowseForFolder('选择安装位置', Directory, False) then DirectoryEdit.Text := Directory;
end;

procedure MinimizeWizard(Sender: TObject);
begin
  SendMessage(WizardForm.Handle, $0112, $F020, 0);
end;

procedure CloseWizard(Sender: TObject);
begin
  if WizardForm.CurPageID = wpFinished then
  begin
    LaunchCheck.Tag := 0;
    GoNext(Sender);
  end
  else if Navigating and (WizardForm.CurPageID <> wpInstalling) then RequestInstallCancel
  else
  begin
    { Inno routes Form.Close through CancelButton.CanFocus. Keep its native
      cancellation control available underneath the custom page. }
    WizardForm.CancelButton.Parent := WizardForm;
    WizardForm.CancelButton.Visible := True;
    WizardForm.CancelButton.Enabled := True;
    WizardForm.Close;
  end;
end;

procedure WizardKeyDown(Sender: TObject; var Key: Word; Shift: TShiftState);
var
  FocusedButton: TBitmapButton;
begin
  if Key = 27 then
  begin
    Key := 0;
    CloseWizard(Sender);
  end
  else if Key = 13 then
  begin
    if WizardForm.ActiveControl is TBitmapButton then
    begin
      Key := 0;
      FocusedButton := TBitmapButton(WizardForm.ActiveControl);
      if FocusedButton.Enabled then FocusedButton.OnClick(FocusedButton);
    end
    else if WizardForm.ActiveControl = DirectoryEdit then
    begin
      Key := 0;
      GoNext(Sender);
    end;
  end;
end;

procedure SetProgress(Percent: Integer);
var
  Width, Height, FillWidth: Integer;
  Canvas: TCanvas;
begin
  if (ProgressBar = nil) or (Percent = LastPercent) then Exit;
  LastPercent := Percent;
  Width := ProgressBar.Bitmap.Width;
  Height := ProgressBar.Bitmap.Height;
  Canvas := ProgressBar.Bitmap.Canvas;
  FillCanvas(Canvas, Width, Height);
  DrawRounded(Canvas, 0, 0, Width, Height, 3, TrackColor, TrackColor);
  FillWidth := (Width * Percent) div 100;
  DrawRounded(Canvas, 0, 0, FillWidth, Height, 3, Orange, Orange);
  ProgressBar.Invalidate;
  PercentLabel.Caption := IntToStr(Percent) + '%';
  ProgressBar.Update;
  PercentLabel.Update;
end;

procedure SetInstallStatus(const Status: String);
begin
  if ProgressStatus = nil then Exit;
  ProgressStatus.Caption := Status;
  ProgressStatus.Update;
end;

procedure BuildTitle(Parent: TWinControl);
var
  Measure: TBitmap;
  TitleWidth, BadgeWidth, LeftEdge: Integer;
  Version: TNewStaticText;
begin
  Measure := TBitmap.Create;
  try
    SetTypography(Measure.Canvas.Font, FontPrimary, 18, 600, TitleColor, False);
    TitleWidth := (Measure.Canvas.TextWidth('专注时光') * 96 + WizardDpi - 1) div WizardDpi;
    SetTypography(Measure.Canvas.Font, 'Segoe UI Variable Text', 12, 400, SecondaryColor, False);
    BadgeWidth := (Measure.Canvas.TextWidth('{#AppReleaseVersion}') * 96 + WizardDpi - 1) div WizardDpi + 16;
  finally
    Measure.Free;
  end;
  LeftEdge := (WindowWidth - TitleWidth - 9 - BadgeWidth) div 2;
  AddText(Parent, '专注时光', LeftEdge, 112, TitleWidth, 18, 600, TitleColor, taCenter);
  AddShape(Parent, LeftEdge + TitleWidth + 9, 115, BadgeWidth, 23, 7, $EAEAEA, $EAEAEA);
  Version := AddText(Parent, '{#AppReleaseVersion}', LeftEdge + TitleWidth + 17, 118,
    BadgeWidth - 16, 12, 400, SecondaryColor, taCenter);
  Version.Height := Dip(16);
  Version.Color := $EAEAEA;
  SetTypography(Version.Font, 'Segoe UI Variable Text', 12, 400, SecondaryColor, False);
end;

procedure BuildPath;
var
  DirectoryLabel: TNewStaticText;
  LabelWidth, BrowseWidth, FieldLeft, FieldWidth, ContentWidth: Integer;
begin
  ContentWidth := WindowWidth - 68;
  LabelWidth := 60;
  BrowseWidth := 84;
  FieldLeft := LabelWidth + 10;
  FieldWidth := ContentWidth - FieldLeft - 12 - BrowseWidth;
  PathPanel := AddPanel(HomePanel, 34, 337, ContentWidth, 88);
  AddShape(PathPanel, 0, 0, ContentWidth, 1, 0, BorderColor, BorderColor);
  DirectoryLabel := AddText(PathPanel, '安装位置', 0, 26, LabelWidth, 13, 400, TitleColor, taLeftJustify);
  DirectoryBorder := AddShape(PathPanel, FieldLeft, 20, FieldWidth, 32, 6, clWhite, BorderColor);
  DirectoryBorder.Anchors := [akLeft, akTop, akRight];
  DirectoryEdit := TNewEdit.Create(WizardForm);
  DirectoryEdit.Parent := PathPanel;
  DirectoryEdit.StyleElements := [];
  DirectoryEdit.Color := clWhite;
  DirectoryEdit.BorderStyle := bsNone;
  DirectoryEdit.AutoSelect := False;
  SetTypography(DirectoryEdit.Font, FontPrimary, 13, 400, TitleColor, False);
  DirectoryEdit.SetBounds(Dip(FieldLeft + 10), Dip(26), Dip(FieldWidth - 20), Dip(20));
  DirectoryEdit.Anchors := [akLeft, akTop, akRight];
  DirectoryEdit.Text := DefaultInstallDirectory;
  DirectoryLabel.FocusControl := DirectoryEdit;
  BrowseDirectory := NewButton(PathPanel, '浏览...', ContentWidth - BrowseWidth, 20, BrowseWidth, 32, @ChooseDirectory);
  BrowseDirectory.Anchors := [akTop, akRight];
  ButtonAppearances[ButtonIndex(BrowseDirectory)].FullSurface := True;
  PaintButton(BrowseDirectory, BackgroundColor, BorderColor, 6, 500, TitleColor, False);
  RequiredSpaceLabel := AddText(PathPanel, '', 0, 61, 175, 12, 400, SecondaryColor, taLeftJustify);
  FreeSpaceLabel := AddText(PathPanel, '', 175, 61, ContentWidth - 175, 12, 400, SecondaryColor, taLeftJustify);
  DirectoryEdit.OnChange := @UpdateDiskSpace;
  FitPathRow;
  UpdateDiskSpace(nil);
  PathPanel.Hide;
end;

procedure BuildHome;
begin
  HomePanel := AddPanel(WizardForm, 0, HeaderHeight, WindowWidth, ExpandedWindowHeight - HeaderHeight);
  BrandPanel := AddPanel(HomePanel, 0, 0, WindowWidth, 180);
  AddLogo(BrandPanel, 18, 80, LogoPath);
  BuildTitle(BrandPanel);
  AddText(BrandPanel, '一款专注与屏蔽工具', 0, 145, WindowWidth, 13, 400, SecondaryColor, taCenter);
  HomePrimary := AddAction(HomePanel, '安装', 138, 196, 274, 48, True, @GoNext);
  HomePrimary.Enabled := False;

  AgreementPanel := AddPanel(HomePanel, 118, 249, 314, 28);
  AgreementCheck := NewButton(AgreementPanel, AgreementCaption, 0, 0, 124, 28, @ToggleCheck);
  PaintCheck(AgreementCheck, AgreementCaption, SecondaryColor);
  AddLink(AgreementPanel, '《用户协议》', 124, 0, 86, Orange, True, @ShowAgreementPlaceholder);
  AddText(AgreementPanel, '和', 210, 5, 18, 13, 400, SecondaryColor, taCenter);
  AddLink(AgreementPanel, '《隐私政策》', 228, 0, 86, Orange, True, @ShowAgreementPlaceholder);
  PathToggle := AddLink(HomePanel, '安装路径', 220, 291, 110, SecondaryColor, False, @TogglePath);
  ButtonAppearances[ButtonIndex(PathToggle)].Kind := PathButton;
  RenderButton(ButtonIndex(PathToggle));
  BuildPath;
  HomePanel.Hide;
end;

procedure BuildInstalling;
begin
  InstallingPanel := AddPanel(WizardForm, 0, HeaderHeight, WindowWidth, WindowHeight - HeaderHeight);
  AddLogo(InstallingPanel, 18, 80, LogoPath);
  AddText(InstallingPanel, '正在安装...', 0, 112, WindowWidth, 18, 600, TitleColor, taCenter);
  AddText(InstallingPanel, '请稍候，正在安装专注时光', 0, 145, WindowWidth, 13, 400, SecondaryColor, taCenter);
  ProgressBar := AddImage(InstallingPanel, 65, 213, 420, 6);
  ProgressBar.Stretch := True;
  ProgressBar.Bitmap.Width := ProgressBar.Width;
  ProgressBar.Bitmap.Height := ProgressBar.Height;
  ProgressStatus := AddText(InstallingPanel, '正在检查安装环境...', 65, 235, 337, 13, 400, TextColor, taLeftJustify);
  PercentLabel := AddText(InstallingPanel, '0%', 402, 235, 83, 13, 600, TitleColor, taRightJustify);
  SetTypography(PercentLabel.Font, FontNumeric, 13, 600, TitleColor, False);
  LastPercent := -1;
  SetProgress(0);
  AddText(InstallingPanel, '安装程序正在配置客户端及必要组件', 0, 304, WindowWidth, 12, 400, SecondaryColor, taCenter);
  InstallingPanel.Hide;
end;

procedure BuildFinished;
begin
  FinishedPanel := AddPanel(WizardForm, 0, HeaderHeight, WindowWidth, WindowHeight - HeaderHeight);
  AddLogo(FinishedPanel, 18, 80, LogoPath);
  AddText(FinishedPanel, '安装完成', 0, 112, WindowWidth, 18, 600, TitleColor, taCenter);
  AddText(FinishedPanel, '专注时光已成功安装到电脑', 0, 145, WindowWidth, 13, 400, SecondaryColor, taCenter);
  LaunchCheck := NewButton(FinishedPanel, LaunchCaption, 199, 195, 152, 28, @ToggleCheck);
  LaunchCheck.Tag := 1;
  PaintCheck(LaunchCheck, LaunchCaption, TitleColor);
  DonePrimary := AddAction(FinishedPanel, '完成', 138, 245, 274, 48, True, @GoNext);
  FinishedPanel.Hide;
end;

procedure InitializeWizard;
begin
  DefaultInstallDirectory := WizardDirValue;
  if PreviousUserClientLocation <> '' then DefaultInstallDirectory := PreviousUserClientLocation;
  ExtractLifecycle;
  if WizardSilent then Exit;

  WizardForm.Caption := '专注时光 安装程序';
  WizardForm.CenterOnShow := False;
  WizardForm.Position := poDesigned;
  WizardForm.BorderStyle := bsNone;
  WizardForm.BorderIcons := [biSystemMenu, biMinimize];
  WizardForm.Color := BackgroundColor;
  WizardForm.KeyPreview := True;
  WizardForm.OnKeyDown := @WizardKeyDown;
  WizardDpi := GetDpiForWindow(WizardForm.Handle);
  if WizardDpi = 0 then WizardDpi := WizardForm.Font.PixelsPerInch;
  InitializeGraphics;
  InitializeWizardFrame;
  WizardForm.OuterNotebook.Top := Dip(HeaderHeight);
  WizardForm.OuterNotebook.Width := Dip(WindowWidth);
  WizardForm.OuterNotebook.Height := Dip(WindowHeight - HeaderHeight - 45);
  WizardForm.BackButton.TabStop := False;
  WizardForm.NextButton.TabStop := False;
  WizardForm.CancelButton.TabStop := False;
  WizardForm.NextButton.Default := False;
  WizardForm.CancelButton.Parent := WizardForm;
  WizardForm.CancelButton.SetBounds(0, Dip(HeaderHeight + 1), Dip(1), Dip(1));

  ExtractTemporaryFile('FocusTimeLogo.png');
  LogoPath := ExpandConstant('{tmp}\FocusTimeLogo.png');
  BuildHome;
  BuildInstalling;
  BuildFinished;
  AddCaptionButton('最小化', WindowWidth - 88, False, @MinimizeWizard);
  CloseButton := AddCaptionButton('关闭', WindowWidth - 44, True, @CloseWizard);
end;
function UserAcceptedAgreements: Boolean;
begin
  if WizardSilent then
  begin
    Result := ExpandConstant('{param:ACCEPTAGREEMENTS|0}') = '1';
    if not Result then Log('Silent installation requires /ACCEPTAGREEMENTS=1.');
  end
  else Result := AgreementCheck.Tag = 1;
  if not Result then SuppressibleMsgBox('请在安装首页勾选同意《用户协议》和《隐私政策》后再安装。',
    mbInformation, MB_OK, IDOK);
end;

function NextButtonClick(PageID: Integer): Boolean;
var
  Code: Integer;
begin
  Result := True;
  if PageID = wpWelcome then
  begin
    Result := UserAcceptedAgreements;
    if Result then
    begin
      if WizardSilent then Result := SelectInstallDirectory(DefaultInstallDirectory)
      else Result := SelectInstallDirectory(DirectoryEdit.Text);
    end;
  end
  else if (PageID = wpFinished) and not WizardSilent and FinishedPanel.Visible and (LaunchCheck.Tag = 1) then
  begin
    Code := 0;
    try
      if not ExecAsOriginalUser(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
        '-NoProfile -NonInteractive -Sta -ExecutionPolicy Bypass -File ' + AddQuotes(ExpandConstant('{#ServiceDirectory}\Launch-FocusApp.ps1')) +
        ' -InstallDirectory ' + AddQuotes(ExpandConstant('{app}')),
        ExpandConstant('{sys}'), SW_HIDE, ewWaitUntilTerminated, Code) then
        Log('启动专注时光失败：' + SysErrorMessage(Code))
      else if Code <> 0 then Log('启动专注时光失败，启动脚本退出代码：' + IntToStr(Code));
    except
      Log('启动专注时光失败：' + GetExceptionMessage);
    end;
  end;
end;

procedure CurPageChanged(PageID: Integer);
begin
  if WizardSilent then Exit;
  HomePanel.Visible := PageID = wpWelcome;
  InstallingPanel.Visible := (PageID = wpInstalling) or
    ((PageID = wpPreparing) and not WizardForm.PreparingLabel.Visible);
  FinishedPanel.Visible := (PageID = wpFinished) and not WizardForm.YesRadio.Visible;
  if HomePanel.Visible then
  begin
    SetHomeHeight;
    UpdateDiskSpace(nil);
    WizardForm.ActiveControl := AgreementCheck;
  end
  else ResizeWizard(WindowHeight);
  if InstallingPanel.Visible then WizardForm.ActiveControl := CloseButton;
  if FinishedPanel.Visible then WizardForm.ActiveControl := DonePrimary;
end;

procedure ShowServiceStagingProgress;
begin
  SetInstallStatus('正在解包后台服务文件...');
end;

function InstallWorkTotal: Int64;
begin
  Result := StagingBytesTotal + 2 * Int64(ServiceBytes) + ClientBytes + HelperBytes;
end;

function StagingMegabytes(Bytes: Int64): String;
begin
  Result := IntToStr(Bytes div 1048576) + '.' + IntToStr(((Bytes mod 1048576) * 10) div 1048576);
end;

procedure ShowStagingFileProgress;
begin
  SetProgress((StagingBytesDone * 100) div InstallWorkTotal);
  SetInstallStatus('正在解包' + StagingSectionName + ' ' + IntToStr(StagingSectionDone) + '/' +
    IntToStr(StagingSectionCount) + '（' + StagingMegabytes(StagingSectionBytes) + '/' +
    StagingMegabytes(StagingSectionTotal) + ' MB）');
end;

procedure BeginStagingSection(const Name: String; Count: Integer; Bytes: Int64);
begin
  StagingSectionName := Name;
  StagingSectionCount := Count;
  StagingSectionTotal := Bytes;
  StagingSectionDone := 0;
  StagingSectionBytes := 0;
  ShowStagingFileProgress;
  Log('FOCUSTIME_EXTRACTION_BEGIN: ' + Name);
end;

procedure StagedFileCompleted(Bytes: Int64);
begin
  StagingBytesDone := StagingBytesDone + Bytes;
  StagingSectionBytes := StagingSectionBytes + Bytes;
  StagingSectionDone := StagingSectionDone + 1;
  if (StagingSectionBytes > StagingSectionTotal) or (StagingSectionDone > StagingSectionCount) then
    RaiseException('解包文件清单与安装包不一致。');
  ShowStagingFileProgress;
  Log('FOCUSTIME_EXTRACTION_PROGRESS: ' + IntToStr(StagingSectionDone) + '/' +
    IntToStr(StagingSectionCount) + ' bytes=' + IntToStr(StagingSectionBytes) + '/' +
    IntToStr(StagingSectionTotal) + ' overall=' + IntToStr(LastPercent));
end;

procedure EndStagingSection;
begin
  if (StagingSectionDone <> StagingSectionCount) or (StagingSectionBytes <> StagingSectionTotal) then
    RaiseException('安装文件解包不完整。');
  Log('FOCUSTIME_EXTRACTION_END: ' + StagingSectionName);
end;

procedure ShowServiceCopyProgress;
begin
  ServiceWorkDone := ServiceBytes;
  SetProgress(((StagingBytesDone + ServiceWorkDone) * 100) div InstallWorkTotal);
  SetInstallStatus('正在复制后台服务文件...');
end;

procedure ShowServiceRegistrationProgress;
begin
  ServiceWorkDone := 2 * Int64(ServiceBytes);
  SetProgress(((StagingBytesDone + ServiceWorkDone) * 100) div InstallWorkTotal);
  SetInstallStatus('正在安装后台服务...');
end;

procedure ShowClientProgress;
begin
  ClientCopyStarted := True;
  SetInstallStatus('正在复制客户端文件...');
end;

procedure CurInstallProgressChanged(CurProgress, MaxProgress: Integer);
var
  ClientWork, Total, Percent: Int64;
begin
  if not ClientCopyStarted or (MaxProgress <= 0) then Exit;
  ClientWork := (Int64(ClientBytes + HelperBytes) * CurProgress) div MaxProgress;
  Total := InstallWorkTotal;
  Percent := ((StagingBytesDone + ServiceWorkDone + ClientWork) * 100) div Total;
  if Percent > 99 then Percent := 99;
  if Percent > LastPercent then SetProgress(Percent);
end;

procedure ShowStartMenuProgress;
begin
  SetInstallStatus('正在创建开始菜单快捷方式...');
end;

procedure ShowDesktopProgress;
begin
  SetInstallStatus('正在创建桌面快捷方式...');
end;
