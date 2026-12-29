{ The window people see while they install DPI Bypass.

  Inno Setup still does all the work. Its own pages stay where they are, hidden behind
  one panel, and the buttons drawn here press theirs. So everything a silent install, an
  upgrade or the uninstaller relies on is untouched, and when this window cannot be
  shown - or Setup has a question it has no picture for - the plain pages come back.

  Drawn with GDI+ and GDI, both part of every Windows this runs on, at the exact scale of
  the screen. Included from DpiBypass.iss, inside its [Code] section. }

type
  TScreenButton = record
    Control: TBitmapButton;
    Kind: Integer;
    Text: String;
    Left, Top, Width, Height: Integer;
    Ticked: Boolean;
    Hovered: Boolean;
    { What was last drawn, so that a button is only drawn again when it changed. }
    Drawn: String;
  end;

  TGdiplusInput = record
    Version, Callback, NoThread, NoCodecs: Longword;
  end;

const
  ScreenWidth = 760;
  ScreenHeight = 470;
  FrameTime = 33;

  { Which of the three pictures is showing. }
  ShowNothing = 0;
  ShowStart = 1;
  ShowInstalling = 2;
  ShowFinished = 3;
  ShowRestart = 4;

  KindPrimary = 0;
  KindQuiet = 1;
  KindTick = 2;
  KindClose = 3;
  KindMinimise = 4;

  ButtonPrimary = 0;
  ButtonSecond = 1;
  ButtonDesktop = 2;
  ButtonAutostart = 3;
  ButtonFolder = 4;
  ButtonMinimise = 5;
  ButtonClose = 6;
  ButtonLast = 6;

  { The app's own dark colours; src/DpiBypass.App/Theme/Dark.xaml has the same values. }
  ColourTop = $0E1626;
  ColourBottom = $15223A;
  ColourBorder = $344765;
  ColourTitle = $F2F5FA;
  ColourText = $9FAAC0;
  ColourFaint = $8E99B1;
  ColourTrack = $2B3550;
  ColourAccent = $4E9BFF;
  ColourCyan = $22D3EE;
  ColourBlue = $3B82F6;
  ColourDone = $4ED88A;

  TextWrap = $810;
  TextRight = $822;
  TextLine = $820;
  TextCentre = $825;
  TextPath = $8824;

  { Where the shield stands, and the column of words to the right of it. }
  ShieldLeft = 82;
  ShieldTop = 120;
  ShieldSize = 230;
  WordsLeft = 400;
  WordsWidth = 312;

function SetTimer(Window, Id, Elapse, Callback: Longword): Longword;
  external 'SetTimer@user32.dll stdcall setuponly';
function KillTimer(Window, Id: Longword): Longword;
  external 'KillTimer@user32.dll stdcall setuponly';
function GetWindowLong(Window: HWND; Index: Integer): Longint;
  external 'GetWindowLongW@user32.dll stdcall setuponly';
function SetWindowLong(Window: HWND; Index: Integer; Value: Longint): Longint;
  external 'SetWindowLongW@user32.dll stdcall setuponly';
function SetWindowPos(Window, After: HWND; X, Y, Width, Height: Integer; Flags: Longword): Boolean;
  external 'SetWindowPos@user32.dll stdcall setuponly';
function GetWindowRect(Window: HWND; var Area: TRect): Boolean;
  external 'GetWindowRect@user32.dll stdcall setuponly';
function MonitorWorkArea(Action, First: Longword; var Area: TRect; Flags: Longword): Boolean;
  external 'SystemParametersInfoW@user32.dll stdcall setuponly';
function SystemSwitch(Action, First: Longword; var Value: Longword; Flags: Longword): Boolean;
  external 'SystemParametersInfoW@user32.dll stdcall setuponly';
function GetCursorPos(var Place: TPoint): Boolean;
  external 'GetCursorPos@user32.dll stdcall setuponly';
function WindowFromPoint(X, Y: Integer): HWND;
  external 'WindowFromPoint@user32.dll stdcall setuponly';
function GetAsyncKeyState(Key: Integer): Smallint;
  external 'GetAsyncKeyState@user32.dll stdcall setuponly';
function ReleaseCapture(): Boolean;
  external 'ReleaseCapture@user32.dll stdcall setuponly';
function IsIconic(Window: HWND): Boolean;
  external 'IsIconic@user32.dll stdcall setuponly';
function GetDCEx(Window: HWND; Region: Longword; Flags: Longword): Longword;
  external 'GetDCEx@user32.dll stdcall setuponly';
function ReleaseDC(Window: HWND; DC: Longword): Integer;
  external 'ReleaseDC@user32.dll stdcall setuponly';
function ValidateRect(Window: HWND; Area: Longword): Boolean;
  external 'ValidateRect@user32.dll stdcall setuponly';
function DrawText(DC: Longword; Text: String; Length: Integer; var Area: TRect; Format: Longword): Integer;
  external 'DrawTextW@user32.dll stdcall setuponly';
function GetDeviceCaps(DC: Longword; Index: Integer): Integer;
  external 'GetDeviceCaps@gdi32.dll stdcall setuponly';
function BitBlt(ToDC: Longword; X, Y, Width, Height: Integer; FromDC: Longword; FromX, FromY: Integer; Operation: Longword): Boolean;
  external 'BitBlt@gdi32.dll stdcall setuponly';
function SelectObject(DC, Item: Longword): Longword;
  external 'SelectObject@gdi32.dll stdcall setuponly';
function DeleteObject(Item: Longword): Boolean;
  external 'DeleteObject@gdi32.dll stdcall setuponly';
function SetTextColor(DC, Colour: Longword): Longword;
  external 'SetTextColor@gdi32.dll stdcall setuponly';
function SetBkMode(DC: Longword; Mode: Integer): Integer;
  external 'SetBkMode@gdi32.dll stdcall setuponly';
function CreateFont(Height, Width, Escapement, Orientation, Weight: Integer; Italic, Underline, Strike, Charset, Precision, Clip, Quality, Family: Longword; Name: String): Longword;
  external 'CreateFontW@gdi32.dll stdcall setuponly';
function AddFontResourceEx(Name: String; Flags, Reserved: Longword): Integer;
  external 'AddFontResourceExW@gdi32.dll stdcall setuponly';
function RemoveFontResourceEx(Name: String; Flags, Reserved: Longword): Boolean;
  external 'RemoveFontResourceExW@gdi32.dll stdcall setuponly';
function DwmSetWindowAttribute(Window: HWND; Attribute: Longword; var Value: Longword; Size: Longword): Integer;
  external 'DwmSetWindowAttribute@dwmapi.dll stdcall delayload setuponly';

function GdiplusStartup(var Token: Longword; var Input: TGdiplusInput; Output: Longword): Integer;
  external 'GdiplusStartup@gdiplus.dll stdcall delayload setuponly';
procedure GdiplusShutdown(Token: Longword);
  external 'GdiplusShutdown@gdiplus.dll stdcall delayload setuponly';
function GdipCreateFromHDC(DC: Longword; var Graphics: Longword): Integer;
  external 'GdipCreateFromHDC@gdiplus.dll stdcall delayload setuponly';
function GdipDeleteGraphics(Graphics: Longword): Integer;
  external 'GdipDeleteGraphics@gdiplus.dll stdcall delayload setuponly';
function GdipSetSmoothingMode(Graphics: Longword; Mode: Integer): Integer;
  external 'GdipSetSmoothingMode@gdiplus.dll stdcall delayload setuponly';
function GdipSetPixelOffsetMode(Graphics: Longword; Mode: Integer): Integer;
  external 'GdipSetPixelOffsetMode@gdiplus.dll stdcall delayload setuponly';
function GdipSetInterpolationMode(Graphics: Longword; Mode: Integer): Integer;
  external 'GdipSetInterpolationMode@gdiplus.dll stdcall delayload setuponly';
function GdipLoadImageFromFile(Name: String; var Image: Longword): Integer;
  external 'GdipLoadImageFromFile@gdiplus.dll stdcall delayload setuponly';
function GdipDisposeImage(Image: Longword): Integer;
  external 'GdipDisposeImage@gdiplus.dll stdcall delayload setuponly';
function GdipCreateBitmapFromScan0(Width, Height, Stride, Format: Integer; Scan: Longword; var Image: Longword): Integer;
  external 'GdipCreateBitmapFromScan0@gdiplus.dll stdcall delayload setuponly';
function GdipGetImageGraphicsContext(Image: Longword; var Graphics: Longword): Integer;
  external 'GdipGetImageGraphicsContext@gdiplus.dll stdcall delayload setuponly';
function GdipDrawImageRectI(Graphics, Image: Longword; X, Y, Width, Height: Integer): Integer;
  external 'GdipDrawImageRectI@gdiplus.dll stdcall delayload setuponly';
function GdipCreateSolidFill(Colour: Longword; var Brush: Longword): Integer;
  external 'GdipCreateSolidFill@gdiplus.dll stdcall delayload setuponly';
function GdipCreateLineBrushFromRectI(var Area: TRect; First, Second: Longword; Mode, Wrap: Integer; var Brush: Longword): Integer;
  external 'GdipCreateLineBrushFromRectI@gdiplus.dll stdcall delayload setuponly';
function GdipCreatePathGradientFromPath(Path: Longword; var Brush: Longword): Integer;
  external 'GdipCreatePathGradientFromPath@gdiplus.dll stdcall delayload setuponly';
function GdipSetPathGradientCenterColor(Brush, Colour: Longword): Integer;
  external 'GdipSetPathGradientCenterColor@gdiplus.dll stdcall delayload setuponly';
function GdipSetPathGradientSurroundColorsWithCount(Brush: Longword; var Colour: Longword; var Count: Integer): Integer;
  external 'GdipSetPathGradientSurroundColorsWithCount@gdiplus.dll stdcall delayload setuponly';
function GdipSetPathGradientSigmaBlend(Brush: Longword; Focus, Scale: Single): Integer;
  external 'GdipSetPathGradientSigmaBlend@gdiplus.dll stdcall delayload setuponly';
function GdipDeleteBrush(Brush: Longword): Integer;
  external 'GdipDeleteBrush@gdiplus.dll stdcall delayload setuponly';
function GdipCreatePath(Mode: Integer; var Path: Longword): Integer;
  external 'GdipCreatePath@gdiplus.dll stdcall delayload setuponly';
function GdipDeletePath(Path: Longword): Integer;
  external 'GdipDeletePath@gdiplus.dll stdcall delayload setuponly';
function GdipAddPathArc(Path: Longword; X, Y, Width, Height, Start, Sweep: Single): Integer;
  external 'GdipAddPathArc@gdiplus.dll stdcall delayload setuponly';
function GdipAddPathEllipse(Path: Longword; X, Y, Width, Height: Single): Integer;
  external 'GdipAddPathEllipse@gdiplus.dll stdcall delayload setuponly';
function GdipClosePathFigure(Path: Longword): Integer;
  external 'GdipClosePathFigure@gdiplus.dll stdcall delayload setuponly';
function GdipFillPath(Graphics, Brush, Path: Longword): Integer;
  external 'GdipFillPath@gdiplus.dll stdcall delayload setuponly';
function GdipDrawPath(Graphics, Pen, Path: Longword): Integer;
  external 'GdipDrawPath@gdiplus.dll stdcall delayload setuponly';
function GdipFillRectangleI(Graphics, Brush: Longword; X, Y, Width, Height: Integer): Integer;
  external 'GdipFillRectangleI@gdiplus.dll stdcall delayload setuponly';
function GdipCreatePen1(Colour: Longword; Width: Single; Measure: Integer; var Pen: Longword): Integer;
  external 'GdipCreatePen1@gdiplus.dll stdcall delayload setuponly';
function GdipSetPenLineCap197819(Pen: Longword; Start, Finish, Dash: Integer): Integer;
  external 'GdipSetPenLineCap197819@gdiplus.dll stdcall delayload setuponly';
function GdipDeletePen(Pen: Longword): Integer;
  external 'GdipDeletePen@gdiplus.dll stdcall delayload setuponly';
function GdipDrawLine(Graphics, Pen: Longword; FromX, FromY, ToX, ToY: Single): Integer;
  external 'GdipDrawLine@gdiplus.dll stdcall delayload setuponly';

var
  Screen: Integer;
  ScreenReady: Boolean;
  { The hidden pages are being walked through because the user pressed the big button. }
  ScreenWalking: Boolean;
  { Setup's Next button is being pressed from here, and not by the Enter key. }
  ScreenPressing: Boolean;
  ScreenStill: Boolean;
  ScreenUpdates: Boolean;
  ScreenScale: Double;

  ScreenPanel: TPanel;
  ScreenImage: TBitmapImage;
  { Everything that does not move, drawn once for each picture. }
  ScreenBack: TBitmap;
  ScreenButtons: array[0..ButtonLast] of TScreenButton;

  ScreenTimer: Longword;
  ScreenDrawing: Boolean;
  ScreenPressed: Boolean;
  { The Tab key was the last thing used, so the button that has the focus is outlined. }
  ScreenKeys: Boolean;
  ScreenMoment: Integer;
  ScreenShown: Double;
  ScreenSpeed: Double;
  ScreenTravel: Double;

  GdiToken: Longword;
  ShieldImage: Longword;
  { The shield at the size it is shown at, because making it smaller well is slow. }
  ShieldDrawn: Longword;

  { How Setup's own window was, for giving it back. }
  PlainStyle: Longint;
  PlainWidth, PlainHeight: Integer;
  PlainNext, PlainBack, PlainCancel: Integer;

function Dip(const Value: Double): Integer;
begin
  Result := Round(Value * ScreenScale);
end;

function Shade(const Opacity, Colour: Longword): Longword;
begin
  Result := (Opacity shl 24) or Colour;
end;

{ Windows wants blue first. }
function Reversed(const Colour: Longword): Longword;
begin
  Result := ((Colour and $FF) shl 16) or (Colour and $FF00) or ((Colour shr 16) and $FF);
end;

procedure Write(const DC: Longword; const Text: String; const Size: Double; const Strong: Boolean;
  const Colour: Longword; const Left, Top, Width, Height: Integer; const Format: Longword);
var
  Face: String;
  Font, Previous: Longword;
  Area: TRect;
begin
  { The weight is in the name. Asked for in numbers as well, it can be drawn bold twice. }
  if Strong then Face := 'Inter SemiBold' else Face := 'Inter';
  Font := CreateFont(-Dip(Size), 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 5, 0, Face);
  Previous := SelectObject(DC, Font);
  SetBkMode(DC, 1);
  SetTextColor(DC, Reversed(Colour));
  Area.Left := Left;
  Area.Top := Top;
  Area.Right := Left + Width;
  Area.Bottom := Top + Height;
  DrawText(DC, Text, -1, Area, Format);
  SelectObject(DC, Previous);
  DeleteObject(Font);
end;

function RoundedPath(const X, Y, Width, Height, Radius: Double): Longword;
var
  Turn: Double;
begin
  Turn := Radius * 2;
  if Turn > Height then Turn := Height;
  if Turn > Width then Turn := Width;
  GdipCreatePath(0, Result);
  GdipAddPathArc(Result, X, Y, Turn, Turn, 180, 90);
  GdipAddPathArc(Result, X + Width - Turn, Y, Turn, Turn, 270, 90);
  GdipAddPathArc(Result, X + Width - Turn, Y + Height - Turn, Turn, Turn, 0, 90);
  GdipAddPathArc(Result, X, Y + Height - Turn, Turn, Turn, 90, 90);
  GdipClosePathFigure(Result);
end;

{ A rounded bar that goes from one colour to another, left to right. }
procedure FillBar(const Graphics: Longword; const X, Y, Width, Height, Radius: Double; const First, Second: Longword);
var
  Path, Brush: Longword;
  Area: TRect;
begin
  if Width < 1 then Exit;
  Path := RoundedPath(X, Y, Width, Height, Radius);
  if First = Second then
    GdipCreateSolidFill(First, Brush)
  else
  begin
    { GDI+ reads this record as left, top, width and height. A pixel wider on both
      sides, or the last column starts over with the first colour. }
    Area.Left := Trunc(X) - 1;
    Area.Top := Trunc(Y) - 1;
    Area.Right := Trunc(Width) + 3;
    Area.Bottom := Trunc(Height) + 3;
    GdipCreateLineBrushFromRectI(Area, First, Second, 0, 3, Brush);
  end;
  GdipFillPath(Graphics, Brush, Path);
  GdipDeleteBrush(Brush);
  GdipDeletePath(Path);
end;

procedure DrawOutline(const Graphics: Longword; const X, Y, Width, Height, Radius, Thick: Double; const Colour: Longword);
var
  Path, Pen: Longword;
begin
  Path := RoundedPath(X, Y, Width, Height, Radius);
  GdipCreatePen1(Colour, Thick, 2, Pen);
  GdipDrawPath(Graphics, Pen, Path);
  GdipDeletePen(Pen);
  GdipDeletePath(Path);
end;

{ A soft round light that fades to nothing at its edge. }
procedure DrawGlow(const Graphics: Longword; const CentreX, CentreY, Radius: Double; const Opacity, Colour: Longword);
var
  Path, Brush, Edge: Longword;
  Count: Integer;
begin
  GdipCreatePath(0, Path);
  GdipAddPathEllipse(Path, CentreX - Radius, CentreY - Radius, Radius * 2, Radius * 2);
  GdipCreatePathGradientFromPath(Path, Brush);
  GdipSetPathGradientCenterColor(Brush, Shade(Opacity, Colour));
  Edge := Shade(0, Colour);
  Count := 1;
  GdipSetPathGradientSurroundColorsWithCount(Brush, Edge, Count);
  GdipSetPathGradientSigmaBlend(Brush, 1, 1);
  GdipFillPath(Graphics, Brush, Path);
  GdipDeleteBrush(Brush);
  GdipDeletePath(Path);
end;

procedure DrawLine(const Graphics: Longword; const FromX, FromY, ToX, ToY, Thick: Double; const Colour: Longword);
var
  Pen: Longword;
begin
  GdipCreatePen1(Colour, Thick, 2, Pen);
  GdipSetPenLineCap197819(Pen, 2, 2, 0);
  GdipDrawLine(Graphics, Pen, FromX, FromY, ToX, ToY);
  GdipDeletePen(Pen);
end;

procedure DrawTick(const Graphics: Longword; const X, Y, Size: Double; const Thick: Double; const Colour: Longword);
begin
  DrawLine(Graphics, X + Size * 0.27, Y + Size * 0.52, X + Size * 0.44, Y + Size * 0.68, Thick, Colour);
  DrawLine(Graphics, X + Size * 0.44, Y + Size * 0.68, X + Size * 0.74, Y + Size * 0.35, Thick, Colour);
end;

function OpenGraphics(const DC: Longword): Longword;
begin
  Result := 0;
  if GdipCreateFromHDC(DC, Result) <> 0 then
    RaiseException('GDI+ gave no drawing surface.');
  GdipSetSmoothingMode(Result, 4);
  GdipSetPixelOffsetMode(Result, 4);
  GdipSetInterpolationMode(Result, 7);
end;

function VersionLine(): String;
begin
  Result := FmtMessage(CustomMessage('ScreenVersion'), ['{#AppVersion}']);
end;

{ The parts of the current picture that stay still. }
procedure DrawBack();
var
  DC, Graphics, Brush: Longword;
  Area: TRect;
  Width, Height: Integer;
  Title, Detail: String;
begin
  Width := ScreenBack.Width;
  Height := ScreenBack.Height;
  DC := ScreenBack.Canvas.Handle;
  Graphics := OpenGraphics(DC);

  Area.Left := 0;
  Area.Top := -1;
  Area.Right := Width;
  Area.Bottom := Height + 2;
  GdipCreateLineBrushFromRectI(Area, Shade(255, ColourTop), Shade(255, ColourBottom), 1, 3, Brush);
  GdipFillRectangleI(Graphics, Brush, 0, 0, Width, Height);
  GdipDeleteBrush(Brush);

  if Screen = ShowFinished then
    DrawGlow(Graphics, Dip(197), Dip(235), Dip(300), 70, ColourDone)
  else
    DrawGlow(Graphics, Dip(197), Dip(235), Dip(300), 95, ColourBlue);
  DrawGlow(Graphics, Dip(110), Dip(180), Dip(190), 45, ColourCyan);
  DrawOutline(Graphics, 0.5, 0.5, Width - 1, Height - 1, 1, 1, Shade(255, ColourBorder));

  if Screen = ShowFinished then
  begin
    FillBar(Graphics, Dip(WordsLeft), Dip(98), Dip(46), Dip(46), Dip(23), Shade(45, ColourDone), Shade(45, ColourDone));
    DrawTick(Graphics, Dip(WordsLeft), Dip(98), Dip(46), 3.2 * ScreenScale, Shade(255, ColourDone));
  end;
  GdipDeleteGraphics(Graphics);

  case Screen of
    ShowStart:
    begin
      Write(DC, '{#AppName}', 36, True, ColourTitle, Dip(WordsLeft - 2), Dip(78), Dip(WordsWidth + 20), Dip(50), TextLine);
      Write(DC, ExpandConstant('{cm:ScreenIntro}'), 14.5, False, ColourText, Dip(WordsLeft), Dip(130), Dip(WordsWidth), Dip(48), TextWrap);
      if ScreenUpdates then
        Detail := CustomMessage('ScreenKept')
      else
        Detail := WizardForm.DirEdit.Text;
      Write(DC, Detail, 12, False, ColourFaint, Dip(WordsLeft), Dip(286), Dip(WordsWidth - 72), Dip(28), TextPath);
    end;
    ShowFinished, ShowRestart:
    begin
      if Screen = ShowRestart then
      begin
        Title := ExpandConstant('{cm:ScreenRestartTitle}');
        Detail := ExpandConstant('{cm:ScreenRestartDetail}');
      end
      else if ScreenUpdates then
      begin
        Title := ExpandConstant('{cm:ScreenUpdatedTitle}');
        Detail := ExpandConstant('{cm:ScreenUpdatedDetail}');
      end
      else
      begin
        Title := ExpandConstant('{cm:ScreenDoneTitle}');
        Detail := ExpandConstant('{cm:ScreenDoneDetail}');
      end;
      Write(DC, Title, 32, True, ColourTitle, Dip(WordsLeft - 1), Dip(160), Dip(WordsWidth + 20), Dip(46), TextLine);
      Write(DC, Detail, 14.5, False, ColourText, Dip(WordsLeft), Dip(212), Dip(WordsWidth), Dip(64), TextWrap);
    end;
  end;
  Write(DC, VersionLine(), 11.5, False, ColourFaint, Dip(WordsLeft), Dip(428), Dip(WordsWidth), Dip(20), TextLine);
end;

{ Packets on their way through the shield, on the three lines the logo has. }
procedure DrawPackets(const Graphics: Longword);
var
  Lane, Index: Integer;
  Place, Length, Middle, Strength, Y: Double;
begin
  for Lane := 0 to 2 do
  begin
    Y := ShieldTop + ShieldSize * (0.387 + Lane * 0.113);
    for Index := 0 to 2 do
    begin
      Length := 34 + ((Lane * 5 + Index * 7) mod 4) * 12;
      Place := ScreenTravel * (1 + ((Lane + Index) mod 3) * 0.12) + Index * 172 + Lane * 61;
      Place := Place - Int(Place / 516) * 516 - 90;
      Middle := Place + Length / 2;
      { Full strength beside the shield, nothing at the edge of the window or of the words. }
      Strength := 1 - Abs(Middle - 197) / 190;
      if Strength > 0 then
      begin
        if Strength > 0.5 then Strength := 0.5;
        FillBar(Graphics, Place * ScreenScale, (Y - 2.5) * ScreenScale, Length * ScreenScale, 5 * ScreenScale, 3 * ScreenScale,
          Shade(Round(Strength * 60), ColourCyan), Shade(Round(Strength * 460), ColourAccent));
      end;
    end;
  end;
end;

{ How far Setup is, from nothing to one. The commands after the files have no measure of
  their own, so the last steps are kept for them. }
function InstallProgress(): Double;
var
  Most: Longint;
begin
  Most := WizardForm.ProgressGauge.Max;
  if (WizardForm.CurPageID <> wpInstalling) or (Most <= 0) then
    Result := 0
  else
    Result := 0.97 * WizardForm.ProgressGauge.Position / Most;
end;

procedure DrawProgress(const DC, Graphics: Longword);
var
  Head, Tail: Double;
  Title, Detail: String;
begin
  FillBar(Graphics, Dip(WordsLeft), Dip(292), Dip(WordsWidth), Dip(8), Dip(4), Shade(255, ColourTrack), Shade(255, ColourTrack));
  if ScreenShown > 0.004 then
    FillBar(Graphics, Dip(WordsLeft), Dip(292), WordsWidth * ScreenScale * ScreenShown, Dip(8), Dip(4), Shade(255, ColourCyan), Shade(255, ColourBlue))
  else if not ScreenStill then
  begin
    { Nothing to measure yet: eases in at one end and out at the other. }
    Head := (ScreenMoment mod 1500) / 1500;
    Head := Head * Head * (3 - 2 * Head) * 1.35;
    Tail := Head - 0.35;
    if Tail < 0 then Tail := 0;
    if Head > 1 then Head := 1;
    if (Head - Tail) * WordsWidth > 8 then
      FillBar(Graphics, (WordsLeft + WordsWidth * Tail) * ScreenScale, Dip(292), WordsWidth * (Head - Tail) * ScreenScale, Dip(8), Dip(4),
        Shade(255, ColourCyan), Shade(255, ColourBlue));
  end;

  if ScreenUpdates then
    Title := ExpandConstant('{cm:ScreenUpdating}')
  else
    Title := ExpandConstant('{cm:ScreenInstalling}');
  Write(DC, FmtMessage(CustomMessage('ScreenPercent'), [IntToStr(Round(ScreenShown * 100))]), 64, True, ColourTitle,
    Dip(WordsLeft - 4), Dip(126), Dip(WordsWidth), Dip(84), TextLine);
  Write(DC, Title, 19, True, ColourTitle, Dip(WordsLeft), Dip(222), Dip(WordsWidth), Dip(28), TextLine);
  Detail := WizardForm.StatusLabel.Caption;
  if not ScreenUpdates and (Detail = ExpandConstant('{cm:ClosingPrevious}')) then
    Detail := ExpandConstant('{cm:ScreenPreparing}');
  Write(DC, Detail, 13.5, False, ColourText, Dip(WordsLeft), Dip(252), Dip(WordsWidth), Dip(24), TextPath);
end;

{ One whole picture, put on the window in a single step so that nothing flickers. }
procedure DrawScreen();
var
  DC, Graphics, WindowDC: Longword;
  Side: Integer;
begin
  DC := ScreenImage.Bitmap.Canvas.Handle;
  BitBlt(DC, 0, 0, ScreenBack.Width, ScreenBack.Height, ScreenBack.Canvas.Handle, 0, 0, $CC0020);
  Graphics := OpenGraphics(DC);
  DrawPackets(Graphics);
  Side := Dip(ShieldSize);
  GdipDrawImageRectI(Graphics, ShieldDrawn, Dip(ShieldLeft), Dip(ShieldTop), Side, Side);
  if Screen = ShowInstalling then
    DrawProgress(DC, Graphics);
  GdipDeleteGraphics(Graphics);

  { Clipped by the buttons, which are windows of their own. }
  WindowDC := GetDCEx(ScreenPanel.Handle, 0, $A);
  BitBlt(WindowDC, 0, 0, ScreenBack.Width, ScreenBack.Height, DC, 0, 0, $CC0020);
  ReleaseDC(ScreenPanel.Handle, WindowDC);
  ValidateRect(ScreenPanel.Handle, 0);
end;

procedure DrawButton(const Index: Integer);
var
  DC, Graphics, Colour, Second: Longword;
  Width, Height, Lift: Integer;
  State: String;
  Focused: Boolean;
  Picture: TBitmap;
begin
  Focused := ScreenKeys and ScreenButtons[Index].Control.Focused;
  State := IntToStr(Screen) + ScreenButtons[Index].Text + IntToStr(Ord(ScreenButtons[Index].Hovered)) +
    IntToStr(Ord(ScreenButtons[Index].Ticked)) + IntToStr(Ord(Focused));
  if State = ScreenButtons[Index].Drawn then Exit;
  ScreenButtons[Index].Drawn := State;

  Width := ScreenButtons[Index].Control.Width;
  Height := ScreenButtons[Index].Control.Height;
  Picture := TBitmap.Create;
  try
    Picture.Width := Width;
    Picture.Height := Height;
    DC := Picture.Canvas.Handle;
    BitBlt(DC, 0, 0, Width, Height, ScreenBack.Canvas.Handle, ScreenButtons[Index].Control.Left, ScreenButtons[Index].Control.Top, $CC0020);
    Graphics := OpenGraphics(DC);
    Lift := 0;
    if ScreenButtons[Index].Hovered then Lift := 1;
    Colour := ColourText;
    if ScreenButtons[Index].Hovered then Colour := ColourTitle;

    case ScreenButtons[Index].Kind of
      KindPrimary:
      begin
        Colour := $2A78E8;
        Second := $3A8DFF;
        if Lift = 1 then
        begin
          Colour := $3A88F5;
          Second := $55A3FF;
        end;
        FillBar(Graphics, 1, 1, Width - 2, Height - 2, Dip(10), Shade(255, Colour), Shade(255, Second));
        if Focused then
          DrawOutline(Graphics, 2, 2, Width - 4, Height - 4, Dip(9), 1.5 * ScreenScale, Shade(190, $FFFFFF));
      end;
      KindQuiet:
      begin
        FillBar(Graphics, 1, 1, Width - 2, Height - 2, Dip(10), Shade(16 + Lift * 18, $FFFFFF), Shade(16 + Lift * 18, $FFFFFF));
        if Focused then
          DrawOutline(Graphics, 2, 2, Width - 4, Height - 4, Dip(9), 1.5 * ScreenScale, Shade(255, ColourAccent));
      end;
      KindTick:
      begin
        if ScreenButtons[Index].Ticked then
        begin
          FillBar(Graphics, Dip(2), (Height - Dip(20)) / 2, Dip(20), Dip(20), Dip(6), Shade(255, ColourAccent), Shade(255, ColourAccent));
          DrawTick(Graphics, Dip(2), (Height - Dip(20)) / 2, Dip(20), 2 * ScreenScale, Shade(255, ColourTop));
        end
        else
          DrawOutline(Graphics, Dip(3), (Height - Dip(18)) / 2, Dip(18), Dip(18), Dip(5), 1.5 * ScreenScale, Shade(255, $5B6B8C));
        if Focused then
          DrawOutline(Graphics, 1, 1, Width - 2, Height - 2, Dip(8), 1.5 * ScreenScale, Shade(200, ColourAccent));
      end;
      KindClose, KindMinimise:
      begin
        if Lift = 1 then
          FillBar(Graphics, 0, 0, Width, Height, Dip(8), Shade(34, $FFFFFF), Shade(34, $FFFFFF));
        if ScreenButtons[Index].Kind = KindClose then
        begin
          DrawLine(Graphics, Width / 2 - Dip(5), Height / 2 - Dip(5), Width / 2 + Dip(5), Height / 2 + Dip(5), 1.3 * ScreenScale, Shade(255, Colour));
          DrawLine(Graphics, Width / 2 + Dip(5), Height / 2 - Dip(5), Width / 2 - Dip(5), Height / 2 + Dip(5), 1.3 * ScreenScale, Shade(255, Colour));
        end
        else
          DrawLine(Graphics, Width / 2 - Dip(5), Height / 2, Width / 2 + Dip(5), Height / 2, 1.3 * ScreenScale, Shade(255, Colour));
      end;
    end;
    GdipDeleteGraphics(Graphics);

    case ScreenButtons[Index].Kind of
      KindPrimary: Write(DC, ScreenButtons[Index].Text, 16, True, $FFFFFF, 0, 0, Width, Height, TextCentre);
      KindQuiet: Write(DC, ScreenButtons[Index].Text, 13, True, ColourTitle, 0, 0, Width, Height, TextCentre);
      KindTick: Write(DC, ScreenButtons[Index].Text, 14, False, ColourTitle, Dip(33), 0, Width - Dip(33), Height, $824);
    end;
    ScreenButtons[Index].Control.Bitmap := Picture;
  finally
    Picture.Free;
  end;
end;

procedure LookAtInput();
var
  Place: TPoint;
  Under: HWND;
  Index: Integer;
  Pressed: Boolean;
begin
  if not GetCursorPos(Place) then Exit;
  Pressed := GetAsyncKeyState(1) < 0;
  if Pressed then
    ScreenKeys := False
  else if (GetAsyncKeyState(9) <> 0) and WizardForm.Active then
    ScreenKeys := True;

  Under := WindowFromPoint(Place.X, Place.Y);
  for Index := 0 to ButtonLast do
    if ScreenButtons[Index].Control.Visible then
    begin
      ScreenButtons[Index].Hovered := ScreenButtons[Index].Control.Handle = Under;
      DrawButton(Index);
    end;

  { There is no title bar, so all of the picture is a handle to move the window by. }
  if Pressed and not ScreenPressed and (Under = ScreenPanel.Handle) then
  begin
    ReleaseCapture();
    PostMessage(WizardForm.Handle, $112, $F012, 0);
  end;
  ScreenPressed := Pressed;
end;

{ One frame further. Called by a timer, and by the waits that let no timer through. }
procedure MoveScreen();
var
  Target, Speed: Double;
begin
  if not ScreenReady or ScreenDrawing or (Screen = ShowNothing) then Exit;
  ScreenDrawing := True;
  try
    if not IsIconic(WizardForm.Handle) then
    begin
      LookAtInput();
      ScreenMoment := (ScreenMoment + FrameTime) mod 6000;
      if Screen = ShowInstalling then
      begin
        Target := InstallProgress();
        if ScreenStill or (Target - ScreenShown < 0.002) then
          ScreenShown := Target
        else
          ScreenShown := ScreenShown + (Target - ScreenShown) * 0.16;
      end;
      if not ScreenStill then
      begin
        Speed := 1.6;
        if Screen = ShowInstalling then Speed := 7;
        ScreenSpeed := ScreenSpeed + (Speed - ScreenSpeed) * 0.05;
        ScreenTravel := ScreenTravel + ScreenSpeed;
      end;
      if not ScreenStill or (Screen = ShowInstalling) then
        DrawScreen();
    end;
  except
    { A frame is never worth an installation. }
  end;
  ScreenDrawing := False;
end;

procedure ScreenTimerProc(Window, Message, Id, Time: Longword);
begin
  MoveScreen();
end;

procedure SetButton(const Index: Integer; const Shown: Boolean; const Text: String; const Left, Top, Width, Height: Double);
begin
  ScreenButtons[Index].Text := Text;
  ScreenButtons[Index].Control.Caption := Text;
  ScreenButtons[Index].Control.SetBounds(Dip(Left), Dip(Top), Dip(Width), Dip(Height));
  ScreenButtons[Index].Drawn := '';
  ScreenButtons[Index].Control.Visible := Shown;
  ScreenButtons[Index].Control.TabStop := Shown and (Index < ButtonMinimise);
end;

{ What a screen reader says about a box, which is a picture to it otherwise. }
procedure NameTick(const Index: Integer);
var
  State: String;
begin
  if ScreenButtons[Index].Ticked then State := 'ScreenTicked' else State := 'ScreenUnticked';
  ScreenButtons[Index].Control.Caption := ScreenButtons[Index].Text + ' (' + ExpandConstant('{cm:' + State + '}') + ')';
end;

procedure HidePlainPages();
begin
  WizardForm.OuterNotebook.Visible := False;
  WizardForm.Bevel.Visible := False;
  { Setup shows and hides these itself on every page, so they are put out of sight. }
  WizardForm.NextButton.Left := -4000;
  WizardForm.BackButton.Left := -4000;
  WizardForm.CancelButton.Left := -4000;
  WizardForm.NextButton.TabStop := False;
  WizardForm.BackButton.TabStop := False;
  WizardForm.CancelButton.TabStop := False;
end;

procedure PlaceWindow(const Width, Height: Integer);
var
  Now: TRect;
begin
  { Around the middle it already has, so it does not jump when the user has moved it. }
  GetWindowRect(WizardForm.Handle, Now);
  SetWindowPos(WizardForm.Handle, 0, (Now.Left + Now.Right - Width) div 2, (Now.Top + Now.Bottom - Height) div 2,
    Width, Height, $34);
end;

{ Shows one of the pictures, and takes the window over from the plain pages if need be. }
procedure ShowScreen(const Which: Integer);
var
  Index: Integer;
  Primary: String;
begin
  if not ScreenReady then Exit;

  if Screen = ShowNothing then
  begin
    { The menu of the window stays, with Setup's About box in it. }
    SetWindowLong(WizardForm.Handle, -16, PlainStyle and not $C40000);
    PlaceWindow(ScreenBack.Width, ScreenBack.Height);
    ScreenPanel.Visible := True;
    ScreenPanel.BringToFront;
  end;
  HidePlainPages();
  if Screen = Which then Exit;
  Screen := Which;
  if Which = ShowInstalling then ScreenShown := 0;

  DrawBack();
  for Index := 0 to ButtonFolder do
    ScreenButtons[Index].Control.Visible := False;
  SetButton(ButtonMinimise, True, ExpandConstant('{cm:ScreenMinimise}'), ScreenWidth - 84, 8, 36, 30);
  SetButton(ButtonClose, True, ExpandConstant('{cm:ScreenClose}'), ScreenWidth - 44, 8, 36, 30);

  case Which of
    ShowStart:
    begin
      if ScreenUpdates then Primary := 'ScreenUpdate' else Primary := 'ScreenInstall';
      SetButton(ButtonDesktop, True, ExpandConstant('{cm:CreateDesktopIcon}'), WordsLeft - 2, 196, WordsWidth, 34);
      SetButton(ButtonAutostart, True, ExpandConstant('{cm:ScreenAutostart}'), WordsLeft - 2, 232, WordsWidth, 34);
      NameTick(ButtonDesktop);
      NameTick(ButtonAutostart);
      SetButton(ButtonFolder, not ScreenUpdates, ExpandConstant('{cm:ScreenChange}'), WordsLeft + WordsWidth - 66, 286, 66, 28);
      SetButton(ButtonPrimary, True, ExpandConstant('{cm:' + Primary + '}'), WordsLeft, 336, WordsWidth, 50);
    end;
    ShowFinished:
    begin
      SetButton(ButtonPrimary, True, ExpandConstant('{cm:ScreenOpen}'), WordsLeft, 336, 206, 50);
      SetButton(ButtonSecond, True, ExpandConstant('{cm:ScreenClose}'), WordsLeft + 216, 336, 96, 50);
    end;
    ShowRestart:
    begin
      SetButton(ButtonPrimary, True, ExpandConstant('{cm:ScreenRestartNow}'), WordsLeft, 336, 206, 50);
      SetButton(ButtonSecond, True, ExpandConstant('{cm:ScreenLater}'), WordsLeft + 216, 336, 96, 50);
    end;
  end;

  for Index := 0 to ButtonLast do
    if ScreenButtons[Index].Control.Visible then DrawButton(Index);
  DrawScreen();
  if (Which <> ShowInstalling) and ScreenPanel.Showing then
    WizardForm.ActiveControl := ScreenButtons[ButtonPrimary].Control;
end;

{ Gives the window back to Setup's own pages, for the questions only those can ask. }
procedure ShowPlainPages();
begin
  if Screen = ShowNothing then Exit;
  Screen := ShowNothing;
  ScreenPanel.Visible := False;
  SetWindowLong(WizardForm.Handle, -16, GetWindowLong(WizardForm.Handle, -16) or (PlainStyle and $C40000));
  PlaceWindow(PlainWidth, PlainHeight);
  WizardForm.OuterNotebook.Visible := True;
  WizardForm.Bevel.Visible := True;
  WizardForm.NextButton.Left := PlainNext;
  WizardForm.BackButton.Left := PlainBack;
  WizardForm.CancelButton.Left := PlainCancel;
  WizardForm.NextButton.TabStop := True;
  WizardForm.BackButton.TabStop := True;
  WizardForm.CancelButton.TabStop := True;
end;

procedure PressNext();
begin
  ScreenPressing := True;
  try
    WizardForm.NextButton.OnClick(WizardForm.NextButton);
  finally
    ScreenPressing := False;
  end;
end;

procedure PassOn(const Index: Integer; const Task: String);
begin
  if ScreenButtons[Index].Ticked then WizardSelectTasks(Task) else WizardSelectTasks('!' + Task);
end;

{ Walks Setup through the pages the first picture stands for. Each of them still checks
  its own answer - the folder, the free space - and stops the walk when it is refused. }
procedure WalkThroughPages();
var
  Page: Integer;
begin
  if ScreenWalking then Exit;
  ScreenWalking := True;
  try
    repeat
      Page := WizardForm.CurPageID;
      { Setup makes the list of choices when it gets to their page, not before. }
      if Page = wpSelectTasks then
      begin
        PassOn(ButtonDesktop, 'desktopicon');
        PassOn(ButtonAutostart, 'autostart');
      end;
      if Page = wpReady then ShowScreen(ShowInstalling);
      PressNext();
    until (WizardForm.CurPageID = Page) or (WizardForm.CurPageID > wpReady);
  finally
    ScreenWalking := False;
  end;

  if WizardForm.CurPageID <= wpReady then
    ShowScreen(ShowStart)
  else if WizardForm.CurPageID = wpPreparing then
    ShowPlainPages();
end;

procedure FinishSetup(const Accept: Boolean);
var
  Index: Integer;
begin
  if Screen = ShowRestart then
  begin
    WizardForm.YesRadio.Checked := Accept;
    WizardForm.NoRadio.Checked := not Accept;
  end
  else
    for Index := 0 to WizardForm.RunList.Items.Count - 1 do
      WizardForm.RunList.Checked[Index] := Accept;
  PressNext();
end;

procedure ScreenButtonClick(Sender: TObject);
var
  Index, Clicked: Integer;
  Folder: String;
begin
  Clicked := -1;
  for Index := 0 to ButtonLast do
    if Sender = ScreenButtons[Index].Control then Clicked := Index;

  case Clicked of
    ButtonPrimary:
      if Screen = ShowStart then WalkThroughPages() else FinishSetup(True);
    ButtonSecond:
      FinishSetup(False);
    ButtonDesktop, ButtonAutostart:
    begin
      ScreenButtons[Clicked].Ticked := not ScreenButtons[Clicked].Ticked;
      NameTick(Clicked);
      DrawButton(Clicked);
    end;
    ButtonFolder:
    begin
      Folder := WizardForm.DirEdit.Text;
      if BrowseForFolder(ExpandConstant('{cm:ScreenFolder}'), Folder, True) then
      begin
        { A chosen folder is where the app's own folder goes, as in Setup's own page. }
        if CompareText(ExtractFileName(Folder), '{#AppName}') <> 0 then
          Folder := AddBackslash(Folder) + '{#AppName}';
        WizardForm.DirEdit.Text := Folder;
        DrawBack();
        DrawScreen();
      end;
    end;
    ButtonMinimise:
      PostMessage(WizardForm.Handle, $112, $F020, 0);
    ButtonClose:
      if (Screen = ShowFinished) or (Screen = ShowRestart) then
        FinishSetup(False)
      else if (WizardForm.CurPageID = wpInstalling) or not ScreenWalking then
        { Setup decides whether it can still be stopped, and asks first. }
        if WizardForm.CancelButton.Enabled then
          WizardForm.CancelButton.OnClick(WizardForm.CancelButton);
  end;
end;

{ Whether the last installation was told not to do this. Setup's own list of choices
  starts out the same way, but does not exist yet when the first picture is drawn. }
function WasRefused(const Task: String): Boolean;
var
  Value: String;
  Found: Boolean;
begin
  Found := False;
  if IsWin64 then
    Found := RegQueryStringValue(HKLM64, UninstallKeyPath(), 'Inno Setup: Deselected Tasks', Value);
  if not Found then
    Found := RegQueryStringValue(HKLM32, UninstallKeyPath(), 'Inno Setup: Deselected Tasks', Value);
  Result := Found and (Pos(',' + Task + ',', ',' + Value + ',') > 0);
end;

{ The Enter key presses Setup's own hidden button. It means the one that has the focus
  here, and the big one when that is a box to tick. }
function NextButtonClick(CurPageID: Integer): Boolean;
var
  Index, Pressed: Integer;
begin
  Result := (Screen = ShowNothing) or (Screen = ShowInstalling) or ScreenPressing;
  if Result then Exit;
  Pressed := ButtonPrimary;
  for Index := 0 to ButtonLast do
    if (ScreenButtons[Index].Kind <> KindTick) and ScreenButtons[Index].Control.Focused then Pressed := Index;
  ScreenButtonClick(ScreenButtons[Pressed].Control);
end;

procedure AddButton(const Index, Kind: Integer);
begin
  ScreenButtons[Index].Kind := Kind;
  ScreenButtons[Index].Control := TBitmapButton.Create(WizardForm);
  ScreenButtons[Index].Control.Parent := ScreenPanel;
  ScreenButtons[Index].Control.Visible := False;
  ScreenButtons[Index].Control.OnClick := @ScreenButtonClick;
  if Kind <= KindTick then
    ScreenButtons[Index].Control.Cursor := crHand;
end;

{ The scale of the screen, or the largest that still fits on it. }
function FittingScale(): Double;
var
  Desk: TRect;
  Fits: Double;
  DC: Longword;
begin
  DC := GetDCEx(WizardForm.Handle, 0, 2);
  Result := GetDeviceCaps(DC, 88) / 96;
  ReleaseDC(WizardForm.Handle, DC);
  if MonitorWorkArea($30, 0, Desk, 0) then
  begin
    Fits := (Desk.Right - Desk.Left) * 0.96 / ScreenWidth;
    if Result > Fits then Result := Fits;
    Fits := (Desk.Bottom - Desk.Top) * 0.96 / ScreenHeight;
    if Result > Fits then Result := Fits;
  end;
end;

procedure CreateScreen();
var
  Input: TGdiplusInput;
  Graphics, Value: Longword;
  Side: Integer;
begin
  ExtractTemporaryFile('setup-shield.png');
  ExtractTemporaryFile('Inter-Regular.ttf');
  ExtractTemporaryFile('Inter-SemiBold.ttf');
  { Only for this process. Without them Windows picks a font of its own. }
  AddFontResourceEx(ExpandConstant('{tmp}\Inter-Regular.ttf'), $10, 0);
  AddFontResourceEx(ExpandConstant('{tmp}\Inter-SemiBold.ttf'), $10, 0);

  Input.Version := 1;
  if GdiplusStartup(GdiToken, Input, 0) <> 0 then
    RaiseException('GDI+ did not start.');
  if GdipLoadImageFromFile(ExpandConstant('{tmp}\setup-shield.png'), ShieldImage) <> 0 then
    RaiseException('The shield could not be read.');

  ScreenScale := FittingScale();
  ScreenUpdates := PreviousInstallDir() <> '';
  Value := 1;
  SystemSwitch($1042, 0, Value, 0);
  ScreenStill := Value = 0;

  Side := Dip(ShieldSize);
  { 32 bits with the colours already multiplied by the opacity, the quickest to draw. }
  if GdipCreateBitmapFromScan0(Side, Side, 0, $E200B, 0, ShieldDrawn) <> 0 then
    RaiseException('No memory for the shield.');
  GdipGetImageGraphicsContext(ShieldDrawn, Graphics);
  GdipSetInterpolationMode(Graphics, 7);
  GdipSetPixelOffsetMode(Graphics, 4);
  GdipDrawImageRectI(Graphics, ShieldImage, 0, 0, Side, Side);
  GdipDeleteGraphics(Graphics);

  ScreenBack := TBitmap.Create;
  ScreenBack.Width := Dip(ScreenWidth);
  ScreenBack.Height := Dip(ScreenHeight);

  ScreenPanel := TPanel.Create(WizardForm);
  ScreenPanel.Parent := WizardForm;
  ScreenPanel.Visible := False;
  ScreenPanel.BevelOuter := bvNone;
  ScreenPanel.SetBounds(0, 0, ScreenBack.Width, ScreenBack.Height);
  ScreenImage := TBitmapImage.Create(WizardForm);
  ScreenImage.Parent := ScreenPanel;
  ScreenImage.SetBounds(0, 0, ScreenBack.Width, ScreenBack.Height);
  ScreenImage.Bitmap.Width := ScreenBack.Width;
  ScreenImage.Bitmap.Height := ScreenBack.Height;

  { In the order the Tab key goes through them. }
  AddButton(ButtonDesktop, KindTick);
  AddButton(ButtonAutostart, KindTick);
  AddButton(ButtonFolder, KindQuiet);
  AddButton(ButtonPrimary, KindPrimary);
  AddButton(ButtonSecond, KindQuiet);
  AddButton(ButtonMinimise, KindMinimise);
  AddButton(ButtonClose, KindClose);

  ScreenButtons[ButtonDesktop].Ticked := not WasRefused('desktopicon');
  ScreenButtons[ButtonAutostart].Ticked := not WasRefused('autostart');

  PlainStyle := GetWindowLong(WizardForm.Handle, -16);
  PlainWidth := WizardForm.Width;
  PlainHeight := WizardForm.Height;
  PlainNext := WizardForm.NextButton.Left;
  PlainBack := WizardForm.BackButton.Left;
  PlainCancel := WizardForm.CancelButton.Left;

  { Rounded corners and the line around them where Windows 11 draws both, and a shadow. }
  try
    Value := 2;
    DwmSetWindowAttribute(WizardForm.Handle, 33, Value, 4);
    Value := Reversed(ColourBorder);
    DwmSetWindowAttribute(WizardForm.Handle, 34, Value, 4);
  except
  end;

  ScreenTimer := SetTimer(0, 0, FrameTime, CreateCallback(@ScreenTimerProc));
  ScreenReady := True;
end;

{ /VERYSILENT has no window at all. /SILENT does: it is what the one line install command
  shows, and it goes straight to the second picture. }
function ScreenWanted(): Boolean;
var
  Index: Integer;
  Contrast: array[0..2] of Longword;
begin
  Result := True;
  for Index := 1 to ParamCount do
    if (CompareText(ParamStr(Index), '/VERYSILENT') = 0) or (CompareText(ParamStr(Index), '/PLAIN') = 0) then
      Result := False;
  if Result and HighContrastActive() then
    Result := False;
end;

procedure InitializeWizard();
begin
  if not ScreenWanted() then Exit;
  try
    CreateScreen();
  except
    { Setup's own pages are all still there. }
    Log('The setup screen could not be made, showing the plain pages: ' + GetExceptionMessage);
    ScreenReady := False;
    if ScreenPanel <> nil then ScreenPanel.Visible := False;
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if not ScreenReady then Exit;
  try
    if CurPageID = wpInstalling then
      ShowScreen(ShowInstalling)
    else if CurPageID = wpFinished then
    begin
      if WizardForm.YesRadio.Visible then ShowScreen(ShowRestart) else ShowScreen(ShowFinished);
    end
    else if CurPageID <= wpReady then
    begin
      if ScreenWalking then HidePlainPages() else ShowScreen(ShowStart);
    end
    else if Screen <> ShowNothing then
      HidePlainPages();
  except
    Log('The setup screen failed, showing the plain pages: ' + GetExceptionMessage);
    ShowPlainPages();
    ScreenReady := False;
  end;
end;

procedure CancelButtonClick(CurPageID: Integer; var Cancel, Confirm: Boolean);
begin
  { Nothing has been changed yet, so there is nothing to be sure about. }
  if (Screen = ShowStart) and (CurPageID <= wpReady) then Confirm := False;
end;

procedure DeinitializeSetup();
begin
  if ScreenTimer <> 0 then KillTimer(0, ScreenTimer);
  ScreenReady := False;
  if GdiToken <> 0 then
  begin
    if ShieldDrawn <> 0 then GdipDisposeImage(ShieldDrawn);
    if ShieldImage <> 0 then GdipDisposeImage(ShieldImage);
    GdiplusShutdown(GdiToken);
    { Or their files could not be deleted. }
    RemoveFontResourceEx(ExpandConstant('{tmp}\Inter-Regular.ttf'), $10, 0);
    RemoveFontResourceEx(ExpandConstant('{tmp}\Inter-SemiBold.ttf'), $10, 0);
  end;
end;
