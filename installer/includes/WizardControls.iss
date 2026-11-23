const
  WindowWidth = 550;
  WindowHeight = 380;
  ExpandedWindowHeight = 472;
  HeaderHeight = 34;
  BackgroundColor = $F7F7F7;
  Orange = $057EFD;
  TitleColor = $2F2118;
  TextColor = $514137;
  SecondaryColor = $857066;
  BorderColor = $DCD5D0;
  TrackColor = $EEE7E3;
  FontPrimary = 'Microsoft YaHei UI';
  FontNumeric = 'Segoe UI Variable Display';

var
  WizardDpi: Integer;
  GraphicsToken: NativeUInt;

type
  TGraphicsStartupInput = record
    Version, Reserved: Cardinal;
    DebugCallback: NativeUInt;
    SuppressBackgroundThread, SuppressExternalCodecs: Integer;
  end;
  TMouseTracking = record
    Size, Flags: Cardinal;
    Window: HWND;
    HoverTime, Reserved: Cardinal;
  end;
  TButtonAppearance = record
    Button: TBitmapButton;
    Text: String;
    Kind, Fill, Stroke, Radius, Size, Weight, Color, FontDpi: Integer;
    Underline, Hovered, Pressed: Boolean;
    FullSurface: Boolean;
  end;
  TButtonDrawItem = record
    ControlType, ControlID, ItemID, Action, State, Padding: Cardinal;
    Window: HWND;
    DC: HDC;
    Bounds: TRect;
    Data: NativeUInt;
  end;

const
  ActionButton = 0;
  LinkButton = 1;
  CheckButton = 2;
  MinimizeButton = 3;
  CloseCaptionButton = 4;
  PathButton = 5;

var
  ButtonAppearances: array of TButtonAppearance;
  ButtonCallback: NativeInt;

function GetDpiForWindow(Window: HWND): Integer;
  external 'GetDpiForWindow@user32.dll stdcall';
function CreateUiFont(Height, Width, Escapement, Orientation, Weight: Integer;
  Italic, Underline, StrikeOut, CharSet, OutputPrecision, ClipPrecision, Quality, PitchAndFamily: Cardinal;
  const Face: String): NativeUInt;
  external 'CreateFontW@gdi32.dll stdcall';
function SetControlSubclass(Window: HWND; Callback: NativeInt; ID, Data: NativeUInt): Boolean;
  external 'SetWindowSubclass@comctl32.dll stdcall';
function RemoveControlSubclass(Window: HWND; Callback: NativeInt; ID: NativeUInt): Boolean;
  external 'RemoveWindowSubclass@comctl32.dll stdcall';
function DefaultControlProc(Window: HWND; Message: Cardinal; WParam: NativeUInt; LParam: NativeInt): NativeInt;
  external 'DefSubclassProc@comctl32.dll stdcall';
function TrackControlMouse(var Tracking: TMouseTracking): Boolean;
  external 'TrackMouseEvent@user32.dll stdcall';
procedure ReadButtonDrawItem(var Destination: TButtonDrawItem; Source: NativeUInt; Count: NativeUInt);
  external 'RtlMoveMemory@kernel32.dll stdcall';
function CopyButtonSurface(Destination: HDC; X, Y, Width, Height: Integer; Source: HDC;
  SourceX, SourceY: Integer; Operation: Cardinal): Boolean;
  external 'BitBlt@gdi32.dll stdcall';
function DrawButtonFocus(DC: HDC; var Bounds: TRect): Boolean;
  external 'DrawFocusRect@user32.dll stdcall';
function GraphicsStartup(var Token: NativeUInt; var Input: TGraphicsStartupInput; Output: NativeUInt): Integer;
  external 'GdiplusStartup@gdiplus.dll stdcall';
procedure GraphicsShutdown(Token: NativeUInt);
  external 'GdiplusShutdown@gdiplus.dll stdcall';
function GdipCreateFromHDC(DC: HDC; var Graphics: NativeUInt): Integer;
  external 'GdipCreateFromHDC@gdiplus.dll stdcall';
function GdipDeleteGraphics(Graphics: NativeUInt): Integer;
  external 'GdipDeleteGraphics@gdiplus.dll stdcall';
function GdipSetSmoothingMode(Graphics: NativeUInt; Mode: Integer): Integer;
  external 'GdipSetSmoothingMode@gdiplus.dll stdcall';
function GdipSetPixelOffsetMode(Graphics: NativeUInt; Mode: Integer): Integer;
  external 'GdipSetPixelOffsetMode@gdiplus.dll stdcall';
function GdipCreateSolidFill(Color: Cardinal; var Brush: NativeUInt): Integer;
  external 'GdipCreateSolidFill@gdiplus.dll stdcall';
function GdipDeleteBrush(Brush: NativeUInt): Integer;
  external 'GdipDeleteBrush@gdiplus.dll stdcall';
function GdipCreatePen1(Color: Cardinal; Width: Single; UnitType: Integer; var Pen: NativeUInt): Integer;
  external 'GdipCreatePen1@gdiplus.dll stdcall';
function GdipSetPenLineCap197819(Pen: NativeUInt; StartCap, EndCap, DashCap: Integer): Integer;
  external 'GdipSetPenLineCap197819@gdiplus.dll stdcall';
function GdipSetPenLineJoin(Pen: NativeUInt; Join: Integer): Integer;
  external 'GdipSetPenLineJoin@gdiplus.dll stdcall';
function GdipDeletePen(Pen: NativeUInt): Integer;
  external 'GdipDeletePen@gdiplus.dll stdcall';
function GdipDrawLineI(Graphics, Pen: NativeUInt; X1, Y1, X2, Y2: Integer): Integer;
  external 'GdipDrawLineI@gdiplus.dll stdcall';
function GdipCreatePath(FillMode: Integer; var Path: NativeUInt): Integer;
  external 'GdipCreatePath@gdiplus.dll stdcall';
function GdipAddPathArcI(Path: NativeUInt; X, Y, Width, Height: Integer; StartAngle, SweepAngle: Single): Integer;
  external 'GdipAddPathArcI@gdiplus.dll stdcall';
function GdipAddPathRectangleI(Path: NativeUInt; X, Y, Width, Height: Integer): Integer;
  external 'GdipAddPathRectangleI@gdiplus.dll stdcall';
function GdipAddPathLineI(Path: NativeUInt; X1, Y1, X2, Y2: Integer): Integer;
  external 'GdipAddPathLineI@gdiplus.dll stdcall';
function GdipClosePathFigure(Path: NativeUInt): Integer;
  external 'GdipClosePathFigure@gdiplus.dll stdcall';
function GdipFillPath(Graphics, Brush, Path: NativeUInt): Integer;
  external 'GdipFillPath@gdiplus.dll stdcall';
function GdipDrawPath(Graphics, Pen, Path: NativeUInt): Integer;
  external 'GdipDrawPath@gdiplus.dll stdcall';
function GdipDeletePath(Path: NativeUInt): Integer;
  external 'GdipDeletePath@gdiplus.dll stdcall';

function Dip(Value: Integer): Integer;
begin
  Result := (Value * WizardDpi + 48) div 96;
end;

procedure SetTypography(Font: TFont; const Family: String; Size, Weight, Color: Integer; Underline: Boolean);
var
  Handle: NativeUInt;
begin
  Handle := CreateUiFont(-Dip(Size), 0, 0, 0, Weight, 0, Ord(Underline), 0, 1, 0, 0, 5, 0, Family);
  if Handle <> 0 then Font.Handle := Handle;
  Font.Color := Color;
end;

procedure InitializeGraphics;
var
  Input: TGraphicsStartupInput;
begin
  Input.Version := 1;
  Input.Reserved := 0;
  Input.DebugCallback := 0;
  Input.SuppressBackgroundThread := 0;
  Input.SuppressExternalCodecs := 0;
  if GraphicsStartup(GraphicsToken, Input, 0) <> 0 then
    RaiseException('Windows 图形组件初始化失败。');
end;

function Argb(Color: Integer): Cardinal;
begin
  Result := $FF000000 or ((Color and $FF) shl 16) or (Color and $FF00) or ((Color shr 16) and $FF);
end;

function BeginVector(Canvas: TCanvas): NativeUInt;
begin
  Result := 0;
  GdipCreateFromHDC(Canvas.Handle, Result);
  GdipSetSmoothingMode(Result, 4);
  GdipSetPixelOffsetMode(Result, 4);
end;

function VectorPen(Color: Integer; Width: Single): NativeUInt;
begin
  Result := 0;
  GdipCreatePen1(Argb(Color), Width * WizardDpi / 96, 2, Result);
  GdipSetPenLineCap197819(Result, 2, 2, 0);
  GdipSetPenLineJoin(Result, 2);
end;

function AddText(Parent: TWinControl; const Caption: String; X, Y, Width, Size, Weight, Color: Integer;
  Alignment: TAlignment): TNewStaticText;
begin
  Result := TNewStaticText.Create(WizardForm);
  Result.Parent := Parent;
  Result.StyleElements := [];
  Result.AutoSize := False;
  Result.SetBounds(Dip(X), Dip(Y), Dip(Width), Dip(Size + 12));
  Result.Caption := Caption;
  Result.Alignment := Alignment;
  Result.ShowAccelChar := False;
  Result.Color := BackgroundColor;
  SetTypography(Result.Font, FontPrimary, Size, Weight, Color, False);
end;

function AddPanel(Parent: TWinControl; X, Y, Width, Height: Integer): TPanel;
begin
  Result := TPanel.Create(WizardForm);
  Result.Parent := Parent;
  Result.StyleElements := [];
  Result.ParentBackground := False;
  Result.BevelOuter := bvNone;
  Result.Color := BackgroundColor;
  Result.SetBounds(Dip(X), Dip(Y), Dip(Width), Dip(Height));
end;

procedure FillCanvas(Canvas: TCanvas; Width, Height: Integer);
var
  Bounds: TRect;
begin
  Bounds.Left := 0;
  Bounds.Top := 0;
  Bounds.Right := Width;
  Bounds.Bottom := Height;
  Canvas.Brush.Style := bsSolid;
  Canvas.Brush.Color := BackgroundColor;
  Canvas.FillRect(Bounds);
end;

procedure DrawRounded(Canvas: TCanvas; X, Y, Width, Height, Radius, Fill, Stroke: Integer);
var
  Graphics, Path, Brush, Pen: NativeUInt;
  Diameter: Integer;
begin
  if (Width <= 0) or (Height <= 0) then Exit;
  if Height = 1 then
  begin
    Canvas.Pen.Color := Stroke;
    Canvas.MoveTo(X, Y);
    Canvas.LineTo(X + Width, Y);
    Exit;
  end;
  Graphics := BeginVector(Canvas);
  GdipCreatePath(0, Path);
  Diameter := Dip(2 * Radius);
  if Diameter > Width then Diameter := Width;
  if Diameter > Height then Diameter := Height;
  if Diameter <= 1 then GdipAddPathRectangleI(Path, X, Y, Width - 1, Height - 1)
  else
  begin
    GdipAddPathArcI(Path, X, Y, Diameter - 1, Diameter - 1, 180, 90);
    GdipAddPathArcI(Path, X + Width - Diameter, Y, Diameter - 1, Diameter - 1, 270, 90);
    GdipAddPathArcI(Path, X + Width - Diameter, Y + Height - Diameter, Diameter - 1, Diameter - 1, 0, 90);
    GdipAddPathArcI(Path, X, Y + Height - Diameter, Diameter - 1, Diameter - 1, 90, 90);
  end;
  GdipClosePathFigure(Path);
  GdipCreateSolidFill(Argb(Fill), Brush);
  GdipFillPath(Graphics, Brush, Path);
  Pen := VectorPen(Stroke, 1);
  GdipDrawPath(Graphics, Pen, Path);
  GdipDeletePen(Pen);
  GdipDeleteBrush(Brush);
  GdipDeletePath(Path);
  GdipDeleteGraphics(Graphics);
end;

function AddImage(Parent: TWinControl; X, Y, Width, Height: Integer): TBitmapImage;
begin
  Result := TBitmapImage.Create(WizardForm);
  Result.Parent := Parent;
  Result.AutoSize := False;
  Result.SetBounds(Dip(X), Dip(Y), Dip(Width), Dip(Height));
end;

procedure AddLogo(Parent: TWinControl; Y, Size: Integer; const LogoPath: String);
var
  Logo: TBitmapImage;
begin
  Logo := AddImage(Parent, (WindowWidth - Size) div 2, Y, Size, Size);
  Logo.BackColor := BackgroundColor;
  Logo.Stretch := True;
  Logo.PngImage.LoadFromFile(LogoPath);
end;

function AddShape(Parent: TWinControl; X, Y, Width, Height, Radius, Fill, Stroke: Integer): TBitmapImage;
begin
  Result := AddImage(Parent, X, Y, Width, Height);
  Result.Bitmap.Width := Result.Width;
  Result.Bitmap.Height := Result.Height;
  FillCanvas(Result.Bitmap.Canvas, Result.Width, Result.Height);
  DrawRounded(Result.Bitmap.Canvas, 0, 0, Result.Width, Result.Height, Radius, Fill, Stroke);
end;

procedure RenderButton(Index: Integer);
var
  Appearance: TButtonAppearance;
  Button: TBitmapButton;
  Canvas: TCanvas;
  Graphics, Pen, Path: NativeUInt;
  Width, Height, Fill, Stroke, Color, BoxTop, Size, XCenter, YCenter, TextLeft: Integer;
begin
  Appearance := ButtonAppearances[Index];
  Button := Appearance.Button;
  Canvas := Button.Bitmap.Canvas;
  Width := Button.Width - 4;
  Height := Button.Height - 4;
  if Appearance.FullSurface then
  begin
    Width := Button.Width;
    Height := Button.Height;
  end;
  Button.Bitmap.Width := Width;
  Button.Bitmap.Height := Height;
  FillCanvas(Canvas, Width, Height);
  Fill := Appearance.Fill;
  Stroke := Appearance.Stroke;
  Color := Appearance.Color;
  if Appearance.Kind = ActionButton then
  begin
    if Fill = Orange then
    begin
      if not Button.Enabled then Fill := $ACCEFA
      else if Appearance.Pressed and Appearance.Hovered then Fill := $0069DA
      else if Appearance.Hovered then Fill := $0073EC;
      Stroke := Fill;
    end
    else if Appearance.Pressed and Appearance.Hovered then Fill := $E2E2E2
    else if Appearance.Hovered then Fill := $EEEEEE;
  end
  else if Appearance.Kind = CloseCaptionButton then
  begin
    if Appearance.Pressed and Appearance.Hovered then Fill := $1F0FC5
    else if Appearance.Hovered then Fill := $2311E8;
    Stroke := Fill;
    if Appearance.Hovered then Color := clWhite;
  end
  else if Appearance.Hovered then
  begin
    if Appearance.Pressed then Fill := $E2E2E2 else Fill := $EEEEEE;
    Stroke := Fill;
  end;

  if Appearance.Kind = CheckButton then
  begin
    BoxTop := (Height - Dip(18)) div 2;
    Size := Dip(18);
    if Button.Tag = 0 then
      DrawRounded(Canvas, 0, BoxTop, Size, Size, 9, Fill, $B8B8B8)
    else
    begin
      DrawRounded(Canvas, 0, BoxTop, Size, Size, 9, Orange, Orange);
      Graphics := BeginVector(Canvas);
      Pen := VectorPen(clWhite, 1.6);
      GdipCreatePath(0, Path);
      GdipAddPathLineI(Path, Dip(4), BoxTop + Dip(9), Dip(8), BoxTop + Dip(13));
      GdipAddPathLineI(Path, Dip(8), BoxTop + Dip(13), Dip(14), BoxTop + Dip(6));
      GdipDrawPath(Graphics, Pen, Path);
      GdipDeletePath(Path);
      GdipDeletePen(Pen);
      GdipDeleteGraphics(Graphics);
    end;
    if Button.Tag = 0 then Button.Caption := Appearance.Text + '（未勾选）'
    else Button.Caption := Appearance.Text + '（已勾选）';
  end
  else DrawRounded(Canvas, 0, 0, Width, Height, Appearance.Radius, Fill, Stroke);

  if (Appearance.Kind = MinimizeButton) or (Appearance.Kind = CloseCaptionButton) then
  begin
    XCenter := Width div 2;
    YCenter := Height div 2;
    Graphics := BeginVector(Canvas);
    Pen := VectorPen(Color, 1.2);
    if Appearance.Kind = CloseCaptionButton then
    begin
      GdipDrawLineI(Graphics, Pen, XCenter - Dip(5), YCenter - Dip(5), XCenter + Dip(5), YCenter + Dip(5));
      GdipDrawLineI(Graphics, Pen, XCenter + Dip(5), YCenter - Dip(5), XCenter - Dip(5), YCenter + Dip(5));
    end
    else GdipDrawLineI(Graphics, Pen, XCenter - Dip(6), YCenter, XCenter + Dip(6), YCenter);
    GdipDeletePen(Pen);
    GdipDeleteGraphics(Graphics);
  end
  else
  begin
    if Appearance.FontDpi <> WizardDpi then
    begin
      SetTypography(Canvas.Font, FontPrimary, Appearance.Size, Appearance.Weight, Color, Appearance.Underline);
      ButtonAppearances[Index].FontDpi := WizardDpi;
    end;
    Canvas.Font.Color := Color;
    Canvas.Brush.Style := bsClear;
    TextLeft := (Width - Canvas.TextWidth(Appearance.Text)) div 2;
    if Appearance.Kind = CheckButton then TextLeft := Dip(28);
    if Appearance.Kind = PathButton then TextLeft := TextLeft - Dip(9);
    Canvas.TextOut(TextLeft, (Height - Canvas.TextHeight(Appearance.Text)) div 2, Appearance.Text);
    if Appearance.Kind = PathButton then
    begin
      XCenter := TextLeft + Canvas.TextWidth(Appearance.Text) + Dip(15);
      YCenter := Height div 2;
      Graphics := BeginVector(Canvas);
      Pen := VectorPen($999999, 1.4);
      GdipCreatePath(0, Path);
      if Button.Tag = 0 then
      begin
        GdipAddPathLineI(Path, XCenter - Dip(4), YCenter - Dip(2), XCenter, YCenter + Dip(2));
        GdipAddPathLineI(Path, XCenter, YCenter + Dip(2), XCenter + Dip(4), YCenter - Dip(2));
      end
      else
      begin
        GdipAddPathLineI(Path, XCenter - Dip(4), YCenter + Dip(2), XCenter, YCenter - Dip(2));
        GdipAddPathLineI(Path, XCenter, YCenter - Dip(2), XCenter + Dip(4), YCenter + Dip(2));
      end;
      GdipDrawPath(Graphics, Pen, Path);
      GdipDeletePath(Path);
      GdipDeletePen(Pen);
      GdipDeleteGraphics(Graphics);
    end;
  end;
  Button.Invalidate;
end;

function ButtonSubclassProc(Window: HWND; Message: Cardinal; WParam: NativeUInt;
  LParam: NativeInt; ID, Data: NativeUInt): NativeInt;
var
  Index: Integer;
  Tracking: TMouseTracking;
  Repaint: Boolean;
  DrawItem: TButtonDrawItem;
begin
  Index := Data;
  if (Message = $BC2B) and ButtonAppearances[Index].FullSurface then { CN_DRAWITEM }
  begin
    ReadButtonDrawItem(DrawItem, LParam, SizeOf(DrawItem));
    CopyButtonSurface(DrawItem.DC, 0, 0, ButtonAppearances[Index].Button.Width,
      ButtonAppearances[Index].Button.Height, ButtonAppearances[Index].Button.Bitmap.Canvas.Handle,
      0, 0, $00CC0020);
    if (DrawItem.State and $0010 <> 0) and (SendMessage(Window, $0129, 0, 0) and 1 = 0) then
    begin
      DrawItem.Bounds.Left := 2;
      DrawItem.Bounds.Top := 2;
      DrawItem.Bounds.Right := DrawItem.Bounds.Right - 2;
      DrawItem.Bounds.Bottom := DrawItem.Bounds.Bottom - 2;
      DrawButtonFocus(DrawItem.DC, DrawItem.Bounds);
    end;
    Result := 1;
    Exit;
  end;
  Repaint := True;
  case Message of
    $0200: begin { WM_MOUSEMOVE }
      ButtonAppearances[Index].Hovered := True;
      Tracking.Size := SizeOf(Tracking);
      Tracking.Flags := 2;
      Tracking.Window := Window;
      Tracking.HoverTime := 0;
      Tracking.Reserved := 0;
      TrackControlMouse(Tracking);
    end;
    $0201: ButtonAppearances[Index].Pressed := True;
    $0202, $0215: ButtonAppearances[Index].Pressed := False; { mouse up / capture lost }
    $02A3: begin
      ButtonAppearances[Index].Hovered := False;
    end;
    $0100: if WParam = 32 then begin
      ButtonAppearances[Index].Pressed := True;
      ButtonAppearances[Index].Hovered := True;
    end;
    $0101, $0008: ButtonAppearances[Index].Pressed := False;
    $000A: begin { WM_ENABLE }
      ButtonAppearances[Index].Pressed := False;
      ButtonAppearances[Index].Hovered := False;
    end;
    $0082: RemoveControlSubclass(Window, ButtonCallback, ID);
  else
    Repaint := False;
  end;
  if Repaint then RenderButton(Index);
  Result := DefaultControlProc(Window, Message, WParam, LParam);
end;

function ButtonIndex(Button: TBitmapButton): Integer;
begin
  for Result := 0 to GetArrayLength(ButtonAppearances) - 1 do
    if ButtonAppearances[Result].Button = Button then Exit;
  Result := -1;
end;

function NewButton(Parent: TWinControl; const Caption: String; X, Y, Width, Height: Integer;
  Click: TNotifyEvent): TBitmapButton;
var
  Index: Integer;
begin
  Result := TBitmapButton.Create(WizardForm);
  Result.Parent := Parent;
  Result.AutoSize := False;
  Result.BackColor := BackgroundColor;
  Result.SetBounds(Dip(X), Dip(Y), Dip(Width), Dip(Height));
  Result.Caption := Caption;
  Result.TabStop := True;
  Result.Cursor := crHand;
  Result.OnClick := Click;
  Index := GetArrayLength(ButtonAppearances);
  SetArrayLength(ButtonAppearances, Index + 1);
  ButtonAppearances[Index].Button := Result;
  ButtonAppearances[Index].Text := Caption;
  ButtonAppearances[Index].Size := 13;
  ButtonAppearances[Index].Fill := BackgroundColor;
  ButtonAppearances[Index].Stroke := BackgroundColor;
  if ButtonCallback = 0 then ButtonCallback := CreateCallback(@ButtonSubclassProc);
  if not SetControlSubclass(Result.Handle, ButtonCallback, 1, Index) then
    RaiseException('无法初始化安装按钮。');
end;

procedure PaintButton(Button: TBitmapButton; Fill, Stroke, Radius, Weight, Color: Integer; Underline: Boolean);
var
  Index: Integer;
begin
  Index := ButtonIndex(Button);
  ButtonAppearances[Index].Fill := Fill;
  ButtonAppearances[Index].Stroke := Stroke;
  ButtonAppearances[Index].Radius := Radius;
  ButtonAppearances[Index].Weight := Weight;
  ButtonAppearances[Index].Color := Color;
  ButtonAppearances[Index].Underline := Underline;
  ButtonAppearances[Index].FontDpi := 0;
  RenderButton(Index);
end;

function AddAction(Parent: TWinControl; const Caption: String; X, Y, Width, Height: Integer;
  Primary: Boolean; Click: TNotifyEvent): TBitmapButton;
begin
  Result := NewButton(Parent, Caption, X, Y, Width, Height, Click);
  if Primary then
  begin
    ButtonAppearances[ButtonIndex(Result)].Size := 15;
    PaintButton(Result, Orange, Orange, 6, 600, clWhite, False);
  end
  else PaintButton(Result, BackgroundColor, BorderColor, 6, 500, TitleColor, False);
end;

function AddLink(Parent: TWinControl; const Caption: String; X, Y, Width, Color: Integer;
  Underline: Boolean; Click: TNotifyEvent): TBitmapButton;
begin
  Result := NewButton(Parent, Caption, X, Y, Width, 28, Click);
  ButtonAppearances[ButtonIndex(Result)].Kind := LinkButton;
  PaintButton(Result, BackgroundColor, BackgroundColor, 4, 500, Color, Underline);
end;

procedure PaintCheck(Button: TBitmapButton; const Caption: String; Color: Integer);
var
  Index: Integer;
begin
  Index := ButtonIndex(Button);
  if ButtonAppearances[Index].Kind <> CheckButton then ButtonAppearances[Index].FontDpi := 0;
  ButtonAppearances[Index].Kind := CheckButton;
  ButtonAppearances[Index].Text := Caption;
  ButtonAppearances[Index].Color := Color;
  ButtonAppearances[Index].Weight := 400;
  RenderButton(Index);
end;

function AddCaptionButton(const Caption: String; X: Integer; IsClose: Boolean; Click: TNotifyEvent): TBitmapButton;
begin
  Result := NewButton(WizardForm, Caption, X, 1, 42, 32, Click);
  if IsClose then ButtonAppearances[ButtonIndex(Result)].Kind := CloseCaptionButton
  else ButtonAppearances[ButtonIndex(Result)].Kind := MinimizeButton;
  Result.Hint := Caption;
  Result.ShowHint := True;
  Result.Cursor := crDefault;
  PaintButton(Result, BackgroundColor, BackgroundColor, 4, 400, $666666, False);
end;

procedure ReleaseWizardControls;
var
  Index: Integer;
begin
  for Index := 0 to GetArrayLength(ButtonAppearances) - 1 do
    RemoveControlSubclass(ButtonAppearances[Index].Button.Handle, ButtonCallback, 1);
  if GraphicsToken <> 0 then GraphicsShutdown(GraphicsToken);
  GraphicsToken := 0;
end;
