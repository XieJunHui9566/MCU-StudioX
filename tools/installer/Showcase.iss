; 三种安装器共享的展示页。素材仅在交互安装时解到安装器的私有临时目录。
#define SxAssets AddBackslash(ShowcaseDirectory) + "Showcase\"
[Setup]
WizardSmallImageFile={#AddBackslash(ShowcaseDirectory)}..\..\src\StudioX.Desktop\Assets\StudioX.png

[Files]
Source: "{#SxAssets}sx-tools.png"; Flags: dontcopy
Source: "{#SxAssets}sx-code.png"; Flags: dontcopy
Source: "{#SxAssets}sx-complete.png"; Flags: dontcopy
Source: "{#SxAssets}sx-cube.png"; Flags: dontcopy
Source: "{#SxAssets}sx-link.png"; Flags: dontcopy
Source: "{#SxAssets}sx-ip.png"; Flags: dontcopy
Source: "{#SxAssets}sx-review.png"; Flags: dontcopy
Source: "{#SxAssets}sx-debug.png"; Flags: dontcopy
Source: "{#AddBackslash(ShowcaseDirectory)}..\..\docs\screenshots\ag32-waveform-0.2.5.1.png"; DestName: "sx-wave.png"; Flags: dontcopy

[CustomMessages]
chinesesimplified.SxPrevious=上一张
chinesesimplified.SxNext=下一张
chinesesimplified.SxPause=暂停轮播
chinesesimplified.SxResume=继续轮播
english.SxPrevious=Previous
english.SxNext=Next
english.SxPause=Pause slides
english.SxResume=Play slides

[Code]
const
  SxCount = 6;
  SxInterval = 7000;
  SxNavy = $492C12;
  SxBlue = $FFCC78;
  SxTrace = $78502A;
  SxWhite = $FFFBF7;
  SxDetail = $EFDEC9;

type
  TSxScene = record
    Name, Category, Title, Subtitle, First, Second, Third: String;
    X, Y, Width, Height: Integer;
  end;

var
  SxScenes: array[0..SxCount-1] of TSxScene;
  SxBanner: TBitmapImage;
  SxPrevious, SxPause, SxNext: TNewButton;
  SxPosition, SxPercent: TNewStaticText;
  SxBackground, SxOverlay: TBitmap;
  SxTimer: UINT_PTR;
  SxStarted: Int64;
  SxCurrent, SxStep, SxPageWidth, SxPageHeight: Integer;
  SxX, SxY, SxW, SxH, SxOldStatus, SxOldFile, SxOldProgress: Integer;
  SxActive, SxPlaying, SxDrawing, SxEnglish: Boolean;

function SxSetTimer(Wnd: HWND; ID: UINT_PTR; Delay: UINT; Callback: NativeInt): UINT_PTR;
  external 'SetTimer@user32.dll stdcall setuponly';
function SxKillTimer(Wnd: HWND; ID: UINT_PTR): BOOL;
  external 'KillTimer@user32.dll stdcall setuponly';
function SxTick: Int64;
  external 'GetTickCount64@kernel32.dll stdcall setuponly';
function SxSystemParameter(Action, Param: UINT; var State: BOOL; Flags: UINT): BOOL;
  external 'SystemParametersInfoW@user32.dll stdcall setuponly';
function SxStretchMode(DC: HDC; Mode: Integer): Integer;
  external 'SetStretchBltMode@gdi32.dll stdcall setuponly';
function SxStretch(Dst: HDC; X,Y,W,H: Integer; Src: HDC; L,T,SW,SH: Integer; Op: DWORD): BOOL;
  external 'StretchBlt@gdi32.dll stdcall setuponly';

procedure SxScene(Index: Integer; Name: String; X,Y,W,H: Integer;
  Category, Title, Subtitle, First, Second, Third: String);
begin
  SxScenes[Index].Name := Name;
  SxScenes[Index].X := X;
  SxScenes[Index].Y := Y;
  SxScenes[Index].Width := W;
  SxScenes[Index].Height := H;
  SxScenes[Index].Category := Category;
  SxScenes[Index].Title := Title;
  SxScenes[Index].Subtitle := Subtitle;
  SxScenes[Index].First := First;
  SxScenes[Index].Second := Second;
  SxScenes[Index].Third := Third;
end;

procedure SxLoadScenes;
begin
  SxEnglish := ActiveLanguage = 'english';
  if SxEnglish then begin
    SxScene(0,'tools',282,147,720,396,'TOOLCHAIN SANDBOX','Tools pinned','to each project',
      'Keep Arm and ESP tools side by side.','Projects pin their own versions','without changing the system PATH.');
    SxScene(1,'code',20,0,558,307,'CODE COMPLETION','From a prefix','to a snippet',
      'Type sw and press Tab to insert','a switch block. Jump through the','fields to complete your code.');
    SxScene(2,'cube',0,0,660,363,'STM32CubeMX','Open your .ioc','in one click',
      'Use CubeMX next to Save to open','the current project in your local','STM32CubeMX installation.');
    SxScene(3,'link',289,81,518,285,'AG32 INTERCONNECT','Wire the MCU','to the FPGA',
      'Drag a GPIO to a logic port to','generate the C interface and','Verilog connections together.');
    SxScene(4,'wave',298,335,624,343,'RTL SIMULATION','Jump to the','next edge',
      'Locate signal transitions, zoom','into a time range and compare','neighboring clock cycles.');
    SxScene(5,'debug',28,105,572,315,'AI AGENT  /  DEBUG','Review a fix,','then step through',
      'Review suggested changes before','applying them. Set a breakpoint','and inspect registers as you step.');
  end else begin
    SxScene(0,'tools',282,147,720,396,'沙箱工具链  /  多平台','不同工程，','各用各的工具链',
      'Arm、ESP 等工具可并存。','每个工程锁定自己的版本，','无需修改系统 PATH。');
    SxScene(1,'code',20,0,558,307,'智能编辑  /  代码补全','输入两个字母，','补全一段代码',
      '输入 sw，按 Tab 插入 switch','代码片段，再依次填写','表达式和分支。');
    SxScene(2,'cube',0,0,660,363,'STM32CubeMX','一键打开','当前工程配置',
      '点击保存旁的 CubeMX 按钮，','用本机的 STM32CubeMX 打开','当前工程的 .ioc 文件。');
    SxScene(3,'link',289,81,518,285,'AG32 片内互联  /  轻量 IP','在画布上连接','MCU 和 FPGA',
      '拖入软 IP，连接 GPIO 和逻辑端口，','同时生成 C 语言接口和','Verilog 连线。');
    SxScene(4,'wave',298,335,624,343,'RTL 仿真  /  波形分析','在波形中','跳到下一个边沿',
      '定位信号跳变，放大选中区间。','切换进制，对比相邻时钟周期','的总线数据。');
    SxScene(5,'debug',28,105,572,315,'AI Agent  /  硬件调试','审阅 AI 修改，','再用断点验证',
      '逐块审阅代码，选择要保留的修改。','调试时单步执行，观察寄存器','的数值变化。');
  end;
end;

procedure SxCopy(Dst: TCanvas; X,Y,W,H: Integer; Src: TCanvas; L,T,SW,SH: Integer);
begin
  if (W <> SW) or (H <> SH) then SxStretchMode(Dst.Handle, 4);
  if not SxStretch(Dst.Handle, X,Y,W,H, Src.Handle, L,T,SW,SH, $00CC0020) then
    RaiseException('Cannot draw installer artwork');
end;

procedure SxPhoto(Dst: TCanvas; X,Y,W,H: Integer; Name: String; L,T,SW,SH: Integer);
var
  Png: TPngImage;
begin
  Png := TPngImage.Create;
  try
    Png.LoadFromFile(ExpandConstant('{tmp}\sx-' + Name + '.png'));
    if (Png.Width < L+SW) or (Png.Height < T+SH) then RaiseException('Unexpected dimensions: ' + Name);
    SxCopy(Dst, X,Y,W,H, Png.Canvas, L,T,SW,SH);
  finally
    Png.Free;
  end;
end;

procedure SxLine(C: TCanvas; X,Y,L,T: Integer; Color: TColor; Size: Integer);
begin
  C.Pen.Color := Color;
  C.Pen.Width := Size;
  C.MoveTo(X,Y);
  C.LineTo(L,T);
end;

procedure SxText(C: TCanvas; X,Y,Size: Integer; Color: TColor; Bold: Boolean; Value: String);
begin
  C.Brush.Style := bsClear;
  if SxEnglish then C.Font.Name := 'Segoe UI' else C.Font.Name := 'Microsoft YaHei UI';
  C.Font.Color := Color;
  if Bold then C.Font.Style := [fsBold] else C.Font.Style := [];
  C.Font.Height := -Size;
  while (C.TextWidth(Value) > SxX - X - SxW div 22) and (Size > 9) do begin
    Size := Size-1;
    C.Font.Height := -Size;
  end;
  C.TextOut(X,Y,Value);
end;

{ 每次换页仅解码当前图片，动效只更新右侧截图，避免在文件复制回调中分配或解码。 }
procedure SxPaintBase;
var
  S: TSxScene;
  C: TCanvas;
  W,H,U,I,L,T: Integer;
begin
  S := SxScenes[SxCurrent];
  W := SxBanner.Width;
  H := SxBanner.Height;
  U := W;
  if U > H * 3 then U := H * 3;
  SxW := U * 54 div 100;
  SxH := SxW * 55 div 100;
  SxX := (W + U) div 2 - SxW - U div 30;
  SxY := (H-SxH) div 2;
  L := (W-U) div 2 + U div 30;
  T := (H-U div 3) div 2;
  SxBackground.Width := W;
  SxBackground.Height := H;
  C := SxBackground.Canvas;
  C.Brush.Style := bsSolid;
  C.Brush.Color := SxNavy;
  C.Pen.Color := SxNavy;
  C.Rectangle(0,0,W,H);
  for I := 0 to 2 do begin
    SxLine(C,SxX-U div 8+I*U div 28,0,SxX-U div 8+I*U div 28+SxY,SxY,SxTrace,1);
    C.LineTo(SxX+U div 7+I*U div 28,SxY);
    SxLine(C,SxX+U div 4+I*U div 24,H,SxX+U div 4+I*U div 24+SxY,H-SxY,SxTrace,1);
    C.LineTo(W,H-SxY);
  end;
  SxLine(C,L,T+U*47 div 1000,L+U div 38,T+U*47 div 1000,SxBlue,2);
  SxText(C,L+U div 25,T+U*33 div 1000,U div 50,SxBlue,True,S.Category);
  SxText(C,L,T+U*77 div 1000,U div 26,SxWhite,True,S.Title);
  SxText(C,L,T+U*127 div 1000,U div 26,SxWhite,True,S.Subtitle);
  SxText(C,L,T+U*200 div 1000,U div 46,SxDetail,False,S.First);
  SxText(C,L,T+U*235 div 1000,U div 46,SxDetail,False,S.Second);
  SxText(C,L,T+U*270 div 1000,U div 46,SxDetail,False,S.Third);
  C.Pen.Width := 1;
  C.Pen.Color := $896F55;
  C.Rectangle(SxX-1,SxY-1,SxX+SxW+1,SxY+SxH+1);
  SxPhoto(C,SxX,SxY,SxW,SxH,S.Name,S.X,S.Y,S.Width,S.Height);
  if SxCurrent = 1 then begin
    SxOverlay.Width := SxW * 79 div 100;
    SxOverlay.Height := SxOverlay.Width * 187 div 596;
    SxPhoto(SxOverlay.Canvas,0,0,SxOverlay.Width,SxOverlay.Height,'complete',0,0,596,187);
  end else if (SxCurrent = 3) or (SxCurrent = 5) then begin
    SxOverlay.Width := SxW;
    SxOverlay.Height := SxH;
    if SxCurrent = 3 then SxPhoto(SxOverlay.Canvas,0,0,SxW,SxH,'ip',3,0,775,426)
    else SxPhoto(SxOverlay.Canvas,0,0,SxW,SxH,'review',282,201,696,383);
  end;
  SxBanner.Bitmap.Width := W;
  SxBanner.Bitmap.Height := H;
  SxCopy(SxBanner.Bitmap.Canvas,0,0,W,H,C,0,0,W,H);
  SxBanner.Hint := S.Category + '  ' + S.Title + ' ' + S.Subtitle + '  ' + S.First + S.Second + S.Third;
  SxPosition.Caption := '0' + IntToStr(SxCurrent+1) + ' / 0' + IntToStr(SxCount);
end;

procedure SxFocus(C: TCanvas; X,Y,W,H: Integer);
begin
  C.Brush.Style := bsClear;
  C.Pen.Color := SxBlue;
  C.Pen.Width := ScaleX(2);
  C.Rectangle(SxX+X*SxW div 1000,SxY+Y*SxH div 1000,
    SxX+(X+W)*SxW div 1000,SxY+(Y+H)*SxH div 1000);
end;

procedure SxAnimate(Elapsed: Integer);
var
  C: TCanvas;
  Step,X,Y,R: Integer;
begin
  if SxCurrent = 3 then begin
    if Elapsed < 3000 then Step := Elapsed div 100 else Step := 30;
  end
  else if SxCurrent = 5 then Step := Elapsed div 1750
  else if SxCurrent = 4 then Step := (Elapsed div 850) mod 6
  else Step := (Elapsed div 1500) mod 2;
  if Step = SxStep then Exit;
  SxStep := Step;
  C := SxBanner.Bitmap.Canvas;
  SxCopy(C,SxX,SxY,SxW,SxH,SxBackground.Canvas,SxX,SxY,SxW,SxH);
  case SxCurrent of
    0: if Step = 0 then SxFocus(C,20,618,850,89) else SxFocus(C,20,709,850,138);
    1: if Step = 0 then SxCopy(C,SxX+SxW div 5,SxY+SxH div 3,SxOverlay.Width,
         SxOverlay.Height,SxOverlay.Canvas,0,0,SxOverlay.Width,SxOverlay.Height);
    2: if Step = 0 then SxFocus(C,356,184,143,118);
    3: if Step = 30 then SxCopy(C,SxX,SxY,SxW,SxH,SxOverlay.Canvas,0,0,SxW,SxH)
    else begin
      if Step < 15 then begin
        X := 178 + Step*44;
        Y := 153;
      end else begin
        X := 803 - (Step-15)*44;
        Y := 255;
      end;
      X := SxX + X*SxW div 1000;
      Y := SxY + Y*SxH div 1000;
      R := ScaleX(3);
      C.Brush.Style := bsSolid;
      C.Brush.Color := SxWhite;
      C.Pen.Color := SxBlue;
      C.Ellipse(X-R,Y-R,X+R+1,Y+R+1);
    end;
    4: begin
      X := SxX + (259+Step*50)*SxW div 624;
      SxLine(C,X,SxY+SxH div 14,X,SxY+SxH,$6CCFFF,ScaleX(2));
    end;
    5: if Step < 2 then SxCopy(C,SxX,SxY,SxW,SxH,SxOverlay.Canvas,0,0,SxW,SxH)
       else if Step = 2 then SxFocus(C,456,741,526,72) else SxFocus(C,24,475,300,87);
  end;
  SxBanner.Invalidate;
end;

procedure SxStop;
begin
  SxActive := False;
  if SxTimer <> 0 then SxKillTimer(0,SxTimer);
  SxTimer := 0;
end;

procedure SxFallback;
begin
  SxStop;
  if SxBanner <> nil then SxBanner.Hide;
  if SxPrevious <> nil then SxPrevious.Hide;
  if SxNext <> nil then SxNext.Hide;
  if SxPause <> nil then SxPause.Hide;
  if SxPercent <> nil then SxPercent.Hide;
  if SxPosition <> nil then SxPosition.Hide;
  WizardForm.StatusLabel.Top := SxOldStatus;
  WizardForm.FilenameLabel.Top := SxOldFile;
  WizardForm.ProgressGauge.Top := SxOldProgress;
end;

procedure SxShow(Index: Integer);
begin
  SxCurrent := (Index + SxCount) mod SxCount;
  SxStarted := SxTick;
  SxStep := -1;
  SxPaintBase;
  SxAnimate(0);
end;

procedure SxClick(Sender: TObject);
begin
  if not SxActive or SxDrawing then Exit;
  try
    if Sender = SxPause then begin
      SxPlaying := not SxPlaying;
      if SxPlaying then SxPause.Caption := CustomMessage('SxPause')
      else SxPause.Caption := CustomMessage('SxResume');
      SxStarted := SxTick;
    end else if Sender = SxNext then SxShow(SxCurrent+1)
    else SxShow(SxCurrent-1);
  except
    Log('Showcase navigation: ' + GetExceptionMessage);
    SxFallback;
  end;
end;

function SxButton(Name: String): TNewButton;
begin
  Result := TNewButton.Create(WizardForm);
  Result.Caption := CustomMessage(Name);
  Result.OnClick := @SxClick;
  Result.Parent := WizardForm.InstallingPage;
end;

function SxLabel: TNewStaticText;
begin
  Result := TNewStaticText.Create(WizardForm);
  Result.AutoSize := False;
  Result.Parent := WizardForm.InstallingPage;
end;

procedure SxLayout;
var
  Gap, B, Y, W, H, Left, BtnW: Integer;
begin
  SxPageWidth := WizardForm.InstallingPage.ClientWidth;
  SxPageHeight := WizardForm.InstallingPage.ClientHeight;
  Left := WizardForm.ProgressGauge.Left;
  W := WizardForm.ProgressGauge.Width;
  Gap := ScaleY(8);
  B := WizardForm.CancelButton.Height;
  H := SxPageHeight - B - WizardForm.ProgressGauge.Height - WizardForm.FilenameLabel.Height -
    WizardForm.StatusLabel.Height - Gap*6;
  if (H < ScaleY(158)) or (W < ScaleX(430)) then begin
    SxFallback;
    Exit;
  end;
  SxBanner.SetBounds(Left,0,W,H);
  Y := H + Gap;
  BtnW := WizardForm.CancelButton.Width;
  SxPrevious.SetBounds(Left,Y,BtnW,B);
  SxPosition.SetBounds(Left+BtnW+Gap,Y+(B-WizardForm.StatusLabel.Height) div 2,
    ScaleX(56),WizardForm.StatusLabel.Height);
  SxNext.SetBounds(SxPosition.Left+SxPosition.Width,Y,BtnW,B);
  SxPause.SetBounds(SxNext.Left+BtnW+Gap,Y,BtnW*4 div 3,B);
  SxPercent.SetBounds(Left+W-ScaleX(72),SxPosition.Top,ScaleX(72),SxPosition.Height);
  WizardForm.StatusLabel.Top := Y+B+Gap*2;
  WizardForm.FilenameLabel.Top := WizardForm.StatusLabel.Top+WizardForm.StatusLabel.Height+Gap div 2;
  WizardForm.ProgressGauge.Top := SxPageHeight-WizardForm.ProgressGauge.Height-Gap;
  SxShow(SxCurrent);
end;

{ 只读原生进度条，避免按文件执行脚本。暂停、换页或素材损坏均不控制安装进度。 }
procedure SxTimerProc(Wnd: HWND; Msg: UINT; ID: UINT_PTR; Tick: DWORD);
var
  Elapsed, Done: Int64;
  Value: String;
begin
  if (ID <> SxTimer) or not SxActive or SxDrawing then Exit;
  SxDrawing := True;
  try
    if (WizardForm.InstallingPage.ClientWidth <> SxPageWidth) or
      (WizardForm.InstallingPage.ClientHeight <> SxPageHeight) then SxLayout;
    if SxActive then begin
      if WizardForm.ProgressGauge.Max > 0 then begin
        Done := WizardForm.ProgressGauge.Position;
        Value := IntToStr(Done*100 div WizardForm.ProgressGauge.Max) + '%';
        if Value <> SxPercent.Caption then SxPercent.Caption := Value;
      end;
      if SxPlaying and WizardForm.Enabled then begin
        Elapsed := SxTick - SxStarted;
        if Elapsed >= SxInterval then SxShow(SxCurrent+1)
        else SxAnimate(Elapsed);
      end;
    end;
  except
    Log('Showcase timer: ' + GetExceptionMessage);
    SxFallback;
  end;
  SxDrawing := False;
end;

procedure CurPageChanged(CurPageID: Integer);
var
  Animations: BOOL;
begin
  if WizardSilent then Exit;
  if CurPageID <> wpInstalling then begin
    SxStop;
    Exit;
  end;
  if SxBanner <> nil then Exit;
  SxOldStatus := WizardForm.StatusLabel.Top;
  SxOldFile := WizardForm.FilenameLabel.Top;
  SxOldProgress := WizardForm.ProgressGauge.Top;
  try
    SxLoadScenes;
    ExtractTemporaryFile('sx-tools.png');
    ExtractTemporaryFile('sx-code.png');
    ExtractTemporaryFile('sx-complete.png');
    ExtractTemporaryFile('sx-cube.png');
    ExtractTemporaryFile('sx-link.png');
    ExtractTemporaryFile('sx-ip.png');
    ExtractTemporaryFile('sx-review.png');
    ExtractTemporaryFile('sx-debug.png');
    ExtractTemporaryFile('sx-wave.png');
    SxBackground := TBitmap.Create;
    SxOverlay := TBitmap.Create;
    SxBanner := TBitmapImage.Create(WizardForm);
    SxBanner.Parent := WizardForm.InstallingPage;
    SxPrevious := SxButton('SxPrevious');
    SxNext := SxButton('SxNext');
    SxPause := SxButton('SxPause');
    SxPosition := SxLabel;
    SxPercent := SxLabel;
    SxPercent.Alignment := taRightJustify;
    SxPlaying := True;
    { SPI_GETCLIENTAREAANIMATION 只读取用户偏好，关闭动画时仍可手动浏览。 }
    if SxSystemParameter($1042,0,Animations,0) and not Animations then begin
      SxPlaying := False;
      SxPause.Caption := CustomMessage('SxResume');
    end;
    SxActive := True;
    SxLayout;
    if not SxActive then Exit;
    SxTimer := SxSetTimer(0,0,100,CreateCallback(@SxTimerProc));
    if SxTimer = 0 then SxFallback;
  except
    Log('Showcase initialization: ' + GetExceptionMessage);
    SxFallback;
  end;
end;

procedure DeinitializeSetup;
begin
  SxStop;
  if SxBackground <> nil then SxBackground.Free;
  if SxOverlay <> nil then SxOverlay.Free;
end;
