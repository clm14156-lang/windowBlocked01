type
  TDirectoryFileInformation = record
    Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh: Cardinal;
    VolumeSerial, SizeHigh, SizeLow, LinkCount, IndexHigh, IndexLow: Cardinal;
  end;
  TDirectoryPin = record
    Handle: THandle;
    Path: String;
    Created: Boolean;
  end;
  TDirectorySecurityAttributes = record
    Length, Padding: Cardinal;
    Descriptor: NativeUInt;
    InheritHandle, TailPadding: Cardinal;
  end;

const
  InvalidHandle = -1;
  DirectoryAttribute = $10;
  ReparseAttribute = $400;
  ShareRead = $1;
  ReadDirectory = $1;
  ShareReadWrite = $3;
  OpenExisting = 3;
  OpenDirectoryNoFollow = $02200000;
  ProcessRedirectionTrustPolicy = 16;

var
  ParentPins: array of TDirectoryPin;
  ClientHandle: THandle;
  ClientPinned: Boolean;
  TemporaryDirectoryHandle: THandle;
  TemporaryDirectoryPinned: Boolean;

function OpenDirectoryHandle(const Name: String; Access, Share: Cardinal; Security: NativeUInt;
  Disposition, Flags: Cardinal; Template: THandle): THandle;
  external 'CreateFileW@kernel32.dll stdcall';
function GetDirectoryInformation(Handle: THandle; var Info: TDirectoryFileInformation): Boolean;
  external 'GetFileInformationByHandle@kernel32.dll stdcall';
function CloseDirectoryHandle(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';
function DirectoryErrorCode: Cardinal;
  external 'GetLastError@kernel32.dll stdcall';
function DirectoryAttributes(const Name: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';
function CreatePathDirectory(const Name: String; var Security: TDirectorySecurityAttributes): Boolean;
  external 'CreateDirectoryW@kernel32.dll stdcall';
function ParseDirectorySecurity(const Sddl: String; Revision: Cardinal; var Descriptor: NativeUInt; Size: NativeUInt): Boolean;
  external 'ConvertStringSecurityDescriptorToSecurityDescriptorW@advapi32.dll stdcall';
function FreeDirectorySecurity(Descriptor: NativeUInt): NativeUInt;
  external 'LocalFree@kernel32.dll stdcall';
function CurrentProcessHandle: THandle;
  external 'GetCurrentProcess@kernel32.dll stdcall';
function GetMitigationPolicy(Process: THandle; Policy: Integer; var Flags: Cardinal; BufferSize: NativeUInt): Boolean;
  external 'GetProcessMitigationPolicy@kernel32.dll stdcall';

function DirectoryRedirectionGuardEnabled: Boolean;
var
  Flags: Cardinal;
begin
  Flags := 0;
  Result := GetMitigationPolicy(CurrentProcessHandle, ProcessRedirectionTrustPolicy, Flags, 4) and (Flags and 1 <> 0);
end;

function DirectoryError(const Path: String; Code: Cardinal): String;
begin
  Result := Format('无法访问或创建目录 %s（Windows 错误 %d：%s）。', [Path, Code, SysErrorMessage(Code)]);
end;

function PinDirectoryWithShare(const Path: String; var Handle: THandle; Share: Cardinal): String;
var
  Info: TDirectoryFileInformation;
begin
  Result := '';
  Handle := OpenDirectoryHandle(Path, ReadDirectory, Share, 0, OpenExisting, OpenDirectoryNoFollow, 0);
  if Handle = InvalidHandle then
    Result := DirectoryError(Path, DirectoryErrorCode)
  else
  begin
    if not GetDirectoryInformation(Handle, Info) then
      Result := DirectoryError(Path, DirectoryErrorCode)
    else if Info.Attributes and ReparseAttribute <> 0 then
      Result := '安装路径中存在符号链接、目录联接点或挂载点：' + Path
    else if Info.Attributes and DirectoryAttribute = 0 then
      Result := '安装路径中的项目不是文件夹：' + Path;
    if Result <> '' then CloseDirectoryHandle(Handle);
  end;
end;

function PinDirectory(const Path: String; var Handle: THandle): String;
var
  Share: Cardinal;
begin
  { Untrusted ancestors must not be changed into reparse points on old Windows. }
  Share := ShareReadWrite;
  if not DirectoryRedirectionGuardEnabled then Share := ShareRead;
  Result := PinDirectoryWithShare(Path, Handle, Share);
end;

function CreateProtectedPathDirectory(const Path: String; var Code: Cardinal): Boolean;
var
  Security: TDirectorySecurityAttributes;
begin
  Result := False;
  { Setup and its uninstaller are x64. SECURITY_ATTRIBUTES has two padding fields. }
  Security.Length := 24;
  Security.Padding := 0;
  Security.InheritHandle := 0;
  Security.TailPadding := 0;
  if not ParseDirectorySecurity('O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)',
      1, Security.Descriptor, 0) then
  begin
    Code := DirectoryErrorCode;
    Exit;
  end;
  try
    Result := CreatePathDirectory(Path, Security);
    if not Result then Code := DirectoryErrorCode;
  finally
    FreeDirectorySecurity(Security.Descriptor);
  end;
end;

function PinClientParents(const Path: String; CreateMissing, AllowMissing: Boolean): String;
var
  Part: String;
  Index, Count: Integer;
  Pin: TDirectoryPin;
  Code: Cardinal;
begin
  Result := '';
  Index := 3;
  while Index < Length(Path) do
  begin
    if Path[Index] = '\' then
    begin
      Part := Copy(Path, 1, Index - 1);
      if Index = 3 then Part := Part + '\';
      Pin.Path := Part;
      Pin.Created := False;
      if AllowMissing and (DirectoryAttributes(Part) = $FFFFFFFF) then
      begin
        Code := DirectoryErrorCode;
        if (Code = 2) or (Code = 3) then Exit;
      end;
      if CreateMissing and (DirectoryAttributes(Part) = $FFFFFFFF) then
      begin
        Code := DirectoryErrorCode;
        if (Code <> 2) and (Code <> 3) then
        begin
          Result := DirectoryError(Part, Code);
          Exit;
        end;
        if not CreateProtectedPathDirectory(Part, Code) then
        begin
          Result := DirectoryError(Part, Code);
          Exit;
        end;
        Pin.Created := True;
      end;
      Result := PinDirectory(Part, Pin.Handle);
      if Result <> '' then Pin.Handle := 0;
      Count := GetArrayLength(ParentPins);
      SetArrayLength(ParentPins, Count + 1);
      ParentPins[Count] := Pin;
      if Result <> '' then Exit;
    end;
    Index := Index + 1;
  end;
  Result := '';
end;

function PinClient(const Path: String): String;
begin
  { The maintenance helper verifies this leaf's protected ACL before payload
    writes. Allow directory writes for Inno's child-file rename operations. }
  Result := PinDirectoryWithShare(Path, ClientHandle, ShareReadWrite);
  ClientPinned := Result = '';
end;

function PrepareDirectoryProtection: String;
var
  TemporaryPath: String;
begin
  Result := '';
  if DirectoryRedirectionGuardEnabled or TemporaryDirectoryPinned then Exit;
  { Protect the extracted elevated helpers too, before they are extracted/run.
    Keep every ancestor open without write/delete sharing until teardown. }
  TemporaryPath := ExpandConstant('{tmp}');
  Result := PinClientParents(TemporaryPath, False, False);
  { Inno creates this leaf with a protected ACL. Its ancestors remain locked. }
  if Result = '' then Result := PinDirectoryWithShare(TemporaryPath, TemporaryDirectoryHandle, ShareReadWrite);
  if Result = '' then
  begin
    TemporaryDirectoryPinned := True;
    Log('Directory protection: pinned temporary directory chain; ancestor write and delete sharing disabled.');
  end
  else Result := '无法锁定安装目录，目录可能正被其他程序修改。请关闭占用目录的程序后重试。' + #13#10 + Result;
end;

procedure ReleaseDirectoryProtection;
begin
  if TemporaryDirectoryPinned then CloseDirectoryHandle(TemporaryDirectoryHandle);
  TemporaryDirectoryPinned := False;
end;

procedure ReleaseClient;
begin
  if ClientPinned then CloseDirectoryHandle(ClientHandle);
  ClientPinned := False;
end;

procedure ReleaseClientParents(RemoveCreated: Boolean);
var
  I: Integer;
begin
  for I := GetArrayLength(ParentPins) - 1 downto 0 do
  begin
    if ParentPins[I].Handle <> 0 then CloseDirectoryHandle(ParentPins[I].Handle);
    if RemoveCreated and ParentPins[I].Created then RemoveDir(ParentPins[I].Path);
  end;
  SetArrayLength(ParentPins, 0);
end;
