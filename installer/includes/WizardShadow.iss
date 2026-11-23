const
  ShadowBlurRadius = 4;
  ShadowDepth = 0;
  ShadowOpacity = 0.12;
  WindowCornerRadius = 8;

type
  TShadowBitmapInfo = record
    HeaderSize: Cardinal;
    Width, Height: Integer;
    Planes, BitCount: Word;
    Compression, ImageSize: Cardinal;
    XPelsPerMeter, YPelsPerMeter: Integer;
    ColorsUsed, ColorsImportant, ColorTable: Cardinal;
  end;
  TShadowBlend = record
    Operation, Flags, SourceAlpha, AlphaFormat: Byte;
  end;
  TShadowSurface = record
    DC: HDC;
    Bitmap, PreviousBitmap, Region: THandle;
    Width, Height, Padding: Integer;
  end;

var
  ShadowWindow: HWND;
  ShadowDC: HDC;
  ShadowBitmap: THandle;
  ShadowWidth, ShadowHeight, ShadowPadding, ShadowDpi: Integer;
  ShadowSurfaces: array[0..1] of TShadowSurface;
  ShadowCacheDpi, ActiveShadowSurface: Integer;
  ShadowUpdating: Boolean;

function CreateShadowPopup(ExStyle: Cardinal; const ClassName, Caption: String; Style: Cardinal;
  X, Y, Width, Height: Integer; Owner, Menu: HWND; Instance, Parameter: NativeUInt): HWND;
  external 'CreateWindowExW@user32.dll stdcall';
function DestroyShadowPopup(Window: HWND): Boolean;
  external 'DestroyWindow@user32.dll stdcall';
function ShowShadowPopup(Window: HWND; Command: Integer): Boolean;
  external 'ShowWindow@user32.dll stdcall';
function ShadowIsWindowVisible(Window: HWND): Boolean;
  external 'IsWindowVisible@user32.dll stdcall';
function ShadowIsIconic(Window: HWND): Boolean;
  external 'IsIconic@user32.dll stdcall';
function CreateShadowDC(DC: HDC): HDC;
  external 'CreateCompatibleDC@gdi32.dll stdcall';
function DeleteShadowDC(DC: HDC): Boolean;
  external 'DeleteDC@gdi32.dll stdcall';
function CreateShadowBitmap(DC: HDC; var Info: TShadowBitmapInfo; Usage: Cardinal;
  var Bits: NativeUInt; Section: THandle; Offset: Cardinal): THandle;
  external 'CreateDIBSection@gdi32.dll stdcall';
function SelectShadowObject(DC: HDC; Handle: THandle): THandle;
  external 'SelectObject@gdi32.dll stdcall';
function DeleteShadowObject(Handle: THandle): Boolean;
  external 'DeleteObject@gdi32.dll stdcall';
procedure CopyShadowRow(Destination: NativeUInt; const Source: String; Count: NativeUInt);
  external 'RtlMoveMemory@kernel32.dll stdcall';
function UpdateShadowLayer(Window: HWND; DestinationDC: HDC; var Destination, Size: TFramePoint;
  SourceDC: HDC; var Source: TFramePoint; ColorKey: Cardinal; var Blend: TShadowBlend; Flags: Cardinal): Boolean;
  external 'UpdateLayeredWindow@user32.dll stdcall';
function CreateFrameRegion(Left, Top, Right, Bottom, Width, Height: Integer): THandle;
  external 'CreateRoundRectRgn@gdi32.dll stdcall';
function ApplyFrameRegion(Window: HWND; Region: THandle; Redraw: Boolean): Integer;
  external 'SetWindowRgn@user32.dll stdcall';
function CreateEmptyFrameRegion(Left, Top, Right, Bottom: Integer): THandle;
  external 'CreateRectRgn@gdi32.dll stdcall';
function CopyFrameRegion(Destination, Source, Other: THandle; Mode: Integer): Integer;
  external 'CombineRgn@gdi32.dll stdcall';
function ShadowGaussianExp(Value: Double): Double;
  external 'exp@msvcrt.dll cdecl';

procedure ReleaseShadowSurface(var Surface: TShadowSurface);
begin
  if Surface.DC <> 0 then
  begin
    if Surface.PreviousBitmap <> 0 then SelectShadowObject(Surface.DC, Surface.PreviousBitmap);
    DeleteShadowDC(Surface.DC);
  end;
  if Surface.Bitmap <> 0 then DeleteShadowObject(Surface.Bitmap);
  if Surface.Region <> 0 then DeleteShadowObject(Surface.Region);
  Surface.DC := 0;
  Surface.Bitmap := 0;
  Surface.PreviousBitmap := 0;
  Surface.Region := 0;
end;

procedure ReleaseShadowCache;
var
  Index: Integer;
begin
  for Index := 0 to 1 do ReleaseShadowSurface(ShadowSurfaces[Index]);
  ShadowDC := 0;
  ShadowBitmap := 0;
  ShadowCacheDpi := 0;
  ActiveShadowSurface := -1;
end;

function RoundedFrameDistance(X, Y: Double; Width, Height, Radius: Integer): Double;
var
  DX, DY, Inside: Double;
begin
  DX := Abs(X - Width / 2.0) - (Width / 2.0 - Radius);
  DY := Abs(Y - Height / 2.0) - (Height / 2.0 - Radius);
  Inside := DX;
  if DY > Inside then Inside := DY;
  if Inside > 0 then Inside := 0;
  if DX < 0 then DX := 0;
  if DY < 0 then DY := 0;
  Result := Sqrt(DX * DX + DY * DY) + Inside - Radius;
end;

procedure GetShadowPixel(X, Y, Width, Height, Padding, Radius: Integer; Sigma: Double;
  var FirstWord, SecondWord: Word);
var
  MainDistance, Distance, Coverage: Double;
  Alpha, BorderAlpha, Gray: Integer;
begin
  MainDistance := RoundedFrameDistance(X - Padding + 0.5, Y - Padding + 0.5, Width, Height, Radius);
  Alpha := 0;
  if MainDistance > 0 then
  begin
    Distance := RoundedFrameDistance(X - Padding + 0.5, Y - Padding - Dip(ShadowDepth) + 0.5,
      Width, Height, Radius);
    if Distance < 0 then Distance := 0;
    if Distance <= Dip(ShadowBlurRadius) then
      Alpha := Round(255 * ShadowOpacity * ShadowGaussianExp(-Distance * Distance / (2 * Sigma * Sigma)));
  end;
  Coverage := 1 - Abs(MainDistance + 0.5);
  if Coverage < 0 then Coverage := 0;
  BorderAlpha := Round(255 * Coverage);
  Gray := (229 * BorderAlpha) div 255;
  Alpha := BorderAlpha + (Alpha * (255 - BorderAlpha)) div 255;
  FirstWord := Gray or (Gray shl 8);
  SecondWord := Gray or (Alpha shl 8);
end;
function RenderShadowSurface(Width, Height: Integer; var Surface: TShadowSurface): Boolean;
var
  Info: TShadowBitmapInfo;
  Bits: NativeUInt;
  X, Y, Pixel, Radius, Band, Padding: Integer;
  BitmapWidth, BitmapHeight: Integer;
  Sigma: Double;
  Row, MiddleRow: String;
  FirstWord, SecondWord, MiddleFirst, MiddleSecond: Word;
begin
  Padding := Dip(ShadowBlurRadius + ShadowDepth + 1);
  BitmapWidth := Width + 2 * Padding;
  BitmapHeight := Height + 2 * Padding;
  Info.HeaderSize := 40;
  Info.Width := BitmapWidth;
  Info.Height := -BitmapHeight;
  Info.Planes := 1;
  Info.BitCount := 32;
  Info.Compression := 0;
  Info.ImageSize := BitmapWidth * BitmapHeight * 4;
  Info.XPelsPerMeter := 0;
  Info.YPelsPerMeter := 0;
  Info.ColorsUsed := 0;
  Info.ColorsImportant := 0;
  Info.ColorTable := 0;
  Surface.DC := CreateShadowDC(0);
  Surface.Bitmap := CreateShadowBitmap(Surface.DC, Info, 0, Bits, 0, 0);
  Result := (Surface.DC <> 0) and (Surface.Bitmap <> 0);
  if not Result then
  begin
    ReleaseShadowSurface(Surface);
    Exit;
  end;
  Surface.PreviousBitmap := SelectShadowObject(Surface.DC, Surface.Bitmap);
  Radius := Dip(WindowCornerRadius);
  Band := Padding + Radius + Dip(2);
  Sigma := Dip(ShadowBlurRadius) / 3.0;
  for Y := 0 to BitmapHeight - 1 do
  begin
    if (Y > Band) and (Y < BitmapHeight - Band) then Row := MiddleRow
    else
    begin
      Row := StringOfChar(#0, BitmapWidth * 2);
      GetShadowPixel(BitmapWidth div 2, Y, Width, Height, Padding, Radius, Sigma, MiddleFirst, MiddleSecond);
      for X := 0 to BitmapWidth - 1 do
      begin
        FirstWord := MiddleFirst;
        SecondWord := MiddleSecond;
        if (X < Band) or (X >= BitmapWidth - Band) then
          GetShadowPixel(X, Y, Width, Height, Padding, Radius, Sigma, FirstWord, SecondWord);
        Pixel := X * 2;
        { Each UTF-16 code unit carries two raw little-endian DIB bytes. }
        Row[Pixel + 1] := Chr(FirstWord);
        Row[Pixel + 2] := Chr(SecondWord);
      end;
      if Y = Band then MiddleRow := Row;
    end;
    CopyShadowRow(Bits + Y * BitmapWidth * 4, Row, BitmapWidth * 4);
  end;
  Surface.Width := Width;
  Surface.Height := Height;
  Surface.Padding := Padding;
  Surface.Region := CreateFrameRegion(0, 0, Width + 1, Height + 1, Radius * 2, Radius * 2);
  Result := Surface.Region <> 0;
  if not Result then ReleaseShadowSurface(Surface);
end;

procedure PrepareWizardShadow;
var
  Bounds: TRect;
  Width: Integer;
begin
  if not FrameGetWindowRect(WizardForm.Handle, Bounds) then Exit;
  Width := Bounds.Right - Bounds.Left;
  if (ShadowCacheDpi = WizardDpi) and (ShadowSurfaces[0].Width = Width) then Exit;
  ReleaseShadowCache;
  if RenderShadowSurface(Width, Dip(WindowHeight), ShadowSurfaces[0]) and
      RenderShadowSurface(Width, Dip(ExpandedWindowHeight), ShadowSurfaces[1]) then
    ShadowCacheDpi := WizardDpi
  else
  begin
    ReleaseShadowCache;
    Log('无法准备安装窗口阴影。');
  end;
end;

procedure UpdateWizardShadow;
var
  Bounds, ShadowBounds: TRect;
  Destination, Size, Source: TFramePoint;
  Blend: TShadowBlend;
  Region: THandle;
  Width, Height, Index, Selected: Integer;
begin
  if ShadowUpdating or (WizardUpdateDepth > 0) or (ShadowWindow = 0) then Exit;
  ShadowUpdating := True;
  try
    if not ShadowIsWindowVisible(WizardForm.Handle) or ShadowIsIconic(WizardForm.Handle) then
    begin
      ShowShadowPopup(ShadowWindow, 0);
      Exit;
    end;
    if not FrameGetWindowRect(WizardForm.Handle, Bounds) then Exit;
    Width := Bounds.Right - Bounds.Left;
    Height := Bounds.Bottom - Bounds.Top;
    Selected := -1;
    if ShadowCacheDpi = WizardDpi then
      for Index := 0 to 1 do
        if (ShadowSurfaces[Index].Width = Width) and (ShadowSurfaces[Index].Height = Height) then Selected := Index;
    if Selected < 0 then Exit;
    ShadowDC := ShadowSurfaces[Selected].DC;
    ShadowBitmap := ShadowSurfaces[Selected].Bitmap;
    ShadowWidth := Width;
    ShadowHeight := Height;
    ShadowPadding := ShadowSurfaces[Selected].Padding;
    ShadowDpi := WizardDpi;
    Destination.X := Bounds.Left - ShadowPadding;
    Destination.Y := Bounds.Top - ShadowPadding;

    if Selected <> ActiveShadowSurface then
    begin
      { Windows owns the applied region. Keep each cached template and apply a copy. }
      Region := CreateEmptyFrameRegion(0, 0, 0, 0);
      if Region <> 0 then
      begin
        if (CopyFrameRegion(Region, ShadowSurfaces[Selected].Region, 0, 5) = 0) or
            (ApplyFrameRegion(WizardForm.Handle, Region, False) = 0) then DeleteShadowObject(Region);
      end;
      Size.X := Width + 2 * ShadowPadding;
      Size.Y := Height + 2 * ShadowPadding;
      Source.X := 0;
      Source.Y := 0;
      Blend.Operation := 0;
      Blend.Flags := 0;
      Blend.SourceAlpha := 255;
      Blend.AlphaFormat := 1;
      if not UpdateShadowLayer(ShadowWindow, 0, Destination, Size, ShadowDC, Source, 0, Blend, 2) then Exit;
      ActiveShadowSurface := Selected;
    end
    else if FrameGetWindowRect(ShadowWindow, ShadowBounds) then
      if (ShadowBounds.Left <> Destination.X) or (ShadowBounds.Top <> Destination.Y) then
        PositionWindow(ShadowWindow, 0, Destination.X, Destination.Y, 0, 0, $0215);

    if not ShadowIsWindowVisible(ShadowWindow) then ShowShadowPopup(ShadowWindow, 4);
  finally
    ShadowUpdating := False;
  end;
end;

procedure InitializeWizardShadow;
begin
  PrepareWizardShadow;
  { Layered, mouse-transparent, tool window, and no activation. }
  ShadowWindow := CreateShadowPopup($080800A0, 'STATIC', '', $80000000,
    0, 0, 0, 0, WizardForm.Handle, 0, 0, 0);
  if ShadowWindow = 0 then Log('无法创建安装窗口阴影。');
end;

procedure ReleaseWizardShadow;
begin
  if ShadowWindow <> 0 then DestroyShadowPopup(ShadowWindow);
  ShadowWindow := 0;
  ReleaseShadowCache;
end;
