type
  TFramePoint = record
    X, Y: Integer;
  end;
  TFrameMonitorInfo = record
    Size: Cardinal;
    MonitorBounds, WorkBounds: TRect;
    Flags: Cardinal;
  end;

var
  FrameCallback: NativeInt;
  CurrentWizardHeight, WizardUpdateDepth: Integer;
  WizardRedrawSuspended: Boolean;

procedure ResizeWizard(Height: Integer); forward;
procedure ApplyWizardDpiLayout; forward;

function GetNativeWindowStyle(Window: HWND; Index: Integer): NativeInt;
  external 'GetWindowLongPtrW@user32.dll stdcall';
function SetNativeWindowStyle(Window: HWND; Index: Integer; Value: NativeInt): NativeInt;
  external 'SetWindowLongPtrW@user32.dll stdcall';
function PositionWindow(Window, InsertAfter: HWND; X, Y, Width, Height: Integer; Flags: Cardinal): Boolean;
  external 'SetWindowPos@user32.dll stdcall';
function FrameScreenToClient(Window: HWND; var Point: TFramePoint): Boolean;
  external 'ScreenToClient@user32.dll stdcall';
function FrameMonitorFromWindow(Window: HWND; Flags: Cardinal): THandle;
  external 'MonitorFromWindow@user32.dll stdcall';
function FrameGetMonitorInfo(Monitor: THandle; var Info: TFrameMonitorInfo): Boolean;
  external 'GetMonitorInfoW@user32.dll stdcall';
function FrameGetWindowRect(Window: HWND; var Bounds: TRect): Boolean;
  external 'GetWindowRect@user32.dll stdcall';
function RedrawWizard(Window: HWND; Area, Region: NativeUInt; Flags: Cardinal): Boolean;
  external 'RedrawWindow@user32.dll stdcall';

function GetWizardWorkArea(var Bounds: TRect): Boolean;
var
  Info: TFrameMonitorInfo;
begin
  Info.Size := SizeOf(Info);
  Result := FrameGetMonitorInfo(FrameMonitorFromWindow(WizardForm.Handle, 2), Info);
  if Result then Bounds := Info.WorkBounds;
end;

#include "WizardShadow.iss"

procedure BeginWizardUpdate;
begin
  if WizardUpdateDepth = 0 then
  begin
    WizardRedrawSuspended := ShadowIsWindowVisible(WizardForm.Handle);
    if WizardRedrawSuspended then SendMessage(WizardForm.Handle, $000B, 0, 0);
  end;
  WizardUpdateDepth := WizardUpdateDepth + 1;
end;

procedure EndWizardUpdate;
begin
  WizardUpdateDepth := WizardUpdateDepth - 1;
  if WizardUpdateDepth > 0 then Exit;
  if WizardRedrawSuspended then SendMessage(WizardForm.Handle, $000B, 1, 0);
  UpdateWizardShadow;
  if WizardRedrawSuspended then RedrawWizard(WizardForm.Handle, 0, 0, $0585);
  WizardRedrawSuspended := False;
end;

procedure ConfigureWizardConstraints;
begin
  { Configure the supported bounds only at startup or when DPI changes. }
  WizardForm.Constraints.MinWidth := 0;
  WizardForm.Constraints.MaxWidth := 0;
  WizardForm.Constraints.MinHeight := 0;
  WizardForm.Constraints.MaxHeight := 0;
  WizardForm.Constraints.MinWidth := Dip(WindowWidth);
  WizardForm.Constraints.MaxWidth := Dip(WindowWidth);
  WizardForm.Constraints.MinHeight := Dip(WindowHeight);
  WizardForm.Constraints.MaxHeight := Dip(ExpandedWindowHeight);
end;

function FrameSubclassProc(Window: HWND; Message: Cardinal; WParam: NativeUInt;
  LParam: NativeInt; ID, Data: NativeUInt): NativeInt;
var
  Point: TFramePoint;
  Index: Integer;
begin
  Result := 0;
  if Message = $02E0 then { WM_DPICHANGED }
  begin
    BeginWizardUpdate;
    try
      Result := DefaultControlProc(Window, Message, WParam, LParam);
      WizardDpi := WParam and $FFFF;
      ConfigureWizardConstraints;
      ApplyWizardDpiLayout;
      ResizeWizard(CurrentWizardHeight);
      PrepareWizardShadow;
      for Index := 0 to GetArrayLength(ButtonAppearances) - 1 do RenderButton(Index);
    finally
      EndWizardUpdate;
    end;
    Exit;
  end;
  case Message of
    $0083: Exit; { WM_NCCALCSIZE keeps the entire window available to the client UI. }
    $0084: begin { WM_NCHITTEST exposes only the empty title strip as draggable. }
      Point.X := LParam and $FFFF;
      Point.Y := (LParam shr 16) and $FFFF;
      if Point.X >= 32768 then Point.X := Point.X - 65536;
      if Point.Y >= 32768 then Point.Y := Point.Y - 65536;
      FrameScreenToClient(Window, Point);
      Result := 1;
      if (Point.Y >= 0) and (Point.Y < Dip(HeaderHeight)) and
          (Point.X >= 0) and (Point.X < Dip(WindowWidth - 92)) then Result := 2;
      Exit;
    end;
    $00A3: Exit;
    $0112: if ((WParam and $FFF0) = $F030) or ((WParam and $FFF0) = $F000) then Exit;
    $0082: RemoveControlSubclass(Window, FrameCallback, ID);
  end;
  Result := DefaultControlProc(Window, Message, WParam, LParam);
  if (Message = $0047) or (Message = $0018) then UpdateWizardShadow;
end;

procedure ResizeWizard(Height: Integer);
var
  Bounds: TRect;
begin
  CurrentWizardHeight := Height;
  if FrameGetWindowRect(WizardForm.Handle, Bounds) then
    if Bounds.Bottom - Bounds.Top <> Dip(Height) then
      { SWP_NOMOVE preserves both coordinates. Keep existing client pixels. }
      if PositionWindow(WizardForm.Handle, 0, 0, 0, Bounds.Right - Bounds.Left, Dip(Height), $001E) and
          (WizardUpdateDepth = 0) then
      begin
        UpdateWizardShadow;
        if ShadowIsWindowVisible(WizardForm.Handle) then RedrawWizard(WizardForm.Handle, 0, 0, $0585);
      end;
end;

procedure PositionWizardAtStartup;
var
  Work: TRect;
  Left, Top: Integer;
begin
  if not GetWizardWorkArea(Work) then Exit;
  Left := Work.Left + (Work.Right - Work.Left - Dip(WindowWidth)) div 2;
  Top := Work.Top + (Work.Bottom - Work.Top - Dip(ExpandedWindowHeight)) div 2;
  if Left < Work.Left then Left := Work.Left;
  if Top < Work.Top then Top := Work.Top;
  PositionWindow(WizardForm.Handle, 0, Left, Top, 0, 0, $0015);
end;

procedure InitializeWizardFrame;
var
  Style: NativeInt;
begin
  FrameCallback := CreateCallback(@FrameSubclassProc);
  if not SetControlSubclass(WizardForm.Handle, FrameCallback, 2, 0) then
    RaiseException('无法初始化安装窗口。');
  Style := GetNativeWindowStyle(WizardForm.Handle, -16);
  Style := (Style or $000A0000) and not $00C50000;
  SetNativeWindowStyle(WizardForm.Handle, -16, Style);
  ConfigureWizardConstraints;
  PositionWindow(WizardForm.Handle, 0, 0, 0, Dip(WindowWidth), Dip(WindowHeight), $0036);
  CurrentWizardHeight := WindowHeight;
  { Reserve room for downward expansion once, before showing the window. }
  PositionWizardAtStartup;
  InitializeWizardShadow;
end;

procedure ReleaseWizardFrame;
begin
  if FrameCallback <> 0 then RemoveControlSubclass(WizardForm.Handle, FrameCallback, 2);
  ReleaseWizardShadow;
end;
