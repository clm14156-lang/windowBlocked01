#Requires -Version 7.2
#Requires -RunAsAdministrator
[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputFile)

$ErrorActionPreference = 'Stop'
$serviceRoot = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'FocusApp Service'
$native = (Join-Path $serviceRoot 'e_sqlite3.dll').Replace('\','\\')
if (!(Test-Path -LiteralPath (Join-Path $serviceRoot 'e_sqlite3.dll'))) { throw 'Installed SQLite library not found.' }
if (!('InstalledUpdateSqliteSnapshot' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
public static class InstalledUpdateSqliteSnapshot {
    [DllImport("$native", CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path,out IntPtr db,int flags,IntPtr vfs);
    [DllImport("$native", CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_close(IntPtr db);
    [DllImport("$native", CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_busy_timeout(IntPtr db,int milliseconds);
    [DllImport("$native", CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_prepare_v2(IntPtr db,[MarshalAs(UnmanagedType.LPUTF8Str)] string sql,int bytes,out IntPtr stmt,IntPtr tail);
    [DllImport("$native", CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_step(IntPtr stmt);
    [DllImport("$native", CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport("$native", CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_column_count(IntPtr stmt);
    [DllImport("$native", CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_column_type(IntPtr stmt,int column);
    [DllImport("$native", CallingConvention=CallingConvention.Cdecl)] static extern IntPtr sqlite3_column_text(IntPtr stmt,int column);
    [DllImport("$native", CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_column_bytes(IntPtr stmt,int column);
    [DllImport("$native", CallingConvention=CallingConvention.Cdecl)] static extern IntPtr sqlite3_column_blob(IntPtr stmt,int column);
    [DllImport("$native", CallingConvention=CallingConvention.Cdecl)] static extern IntPtr sqlite3_errmsg(IntPtr db);
    static string Text(IntPtr pointer) { return Marshal.PtrToStringUTF8(pointer) ?? ""; }
    static List<string[]> Query(IntPtr db,string sql,bool hashRows) {
        IntPtr statement;
        if(sqlite3_prepare_v2(db,sql,-1,out statement,IntPtr.Zero)!=0) throw new InvalidOperationException(Text(sqlite3_errmsg(db)));
        var rows=new List<string[]>();
        try {
            int code;
            while((code=sqlite3_step(statement))==100) {
                int count=sqlite3_column_count(statement); var fields=new string[count];
                for(int i=0;i<count;i++) {
                    if(!hashRows) fields[i]=Text(sqlite3_column_text(statement,i));
                    else { int type=sqlite3_column_type(statement,i); int size=sqlite3_column_bytes(statement,i); var bytes=new byte[size];
                        var pointer=sqlite3_column_blob(statement,i); if(size>0) Marshal.Copy(pointer,bytes,0,size);
                        fields[i]=type.ToString()+":"+Convert.ToBase64String(bytes); }
                }
                rows.Add(fields);
            }
            if(code!=101) throw new InvalidOperationException(Text(sqlite3_errmsg(db)));
            return rows;
        } finally { sqlite3_finalize(statement); }
    }
    public static object Read(string path) {
        IntPtr db; int result=sqlite3_open_v2(path,out db,1,IntPtr.Zero); // SQLITE_OPEN_READONLY
        if(result!=0) { if(db!=IntPtr.Zero) sqlite3_close(db); throw new InvalidOperationException("Cannot open installed database read-only: "+path); }
        try {
            sqlite3_busy_timeout(db,5000);
            Query(db,"BEGIN",false);
            var tables=new List<object>();
            foreach(var table in Query(db,"SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name",false)) {
                var rows=Query(db,"SELECT * FROM \""+table[0].Replace("\"","\"\"")+"\"",true)
                    .Select(row=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|",row))))).OrderBy(row=>row,StringComparer.Ordinal).ToArray();
                tables.Add(new { name=table[0], count=rows.Length, rowHashes=rows,
                    sha256=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",rows)))) });
            }
            var snapshot=new { integrity=Query(db,"PRAGMA integrity_check",false).Select(row=>row[0]).ToArray(),
                foreignKeyErrors=Query(db,"PRAGMA foreign_key_check",false).Count,tables=tables };
            Query(db,"ROLLBACK",false);
            return snapshot;
        } finally { sqlite3_close(db); }
    }
}
"@
}
$registration = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{9ED4ACF8-F19E-4DFD-863D-38E7CA3DEA62}_is1'
$clientRoot = $registration.'Inno Setup: App Path'
$dataRoot = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'FocusApp\Data'
$serviceInfo = Get-CimInstance Win32_Service -Filter "Name='FocusAppService'"
$databases = foreach ($file in Get-ChildItem -LiteralPath $dataRoot -Filter '*.db' -File -Recurse) {
    [ordered]@{ path=$file.FullName.Substring($dataRoot.Length+1); fileSha256=$(if($serviceInfo.State -ne 'Running'){(Get-FileHash -LiteralPath $file.FullName).Hash}else{$null});
        contents=[InstalledUpdateSqliteSnapshot]::Read($file.FullName) }
}
$components = foreach ($root in $clientRoot,$serviceRoot) {
    foreach ($file in Get-ChildItem -LiteralPath $root -Filter 'FocusApp.*' -File | Where-Object Extension -In '.exe','.dll') {
        [ordered]@{ path=$file.FullName; version=$file.VersionInfo.ProductVersion; sha256=(Get-FileHash -LiteralPath $file.FullName).Hash }
    }
}
$report = [ordered]@{
    capturedAt=[DateTimeOffset]::Now; installedVersion=$registration.DisplayVersion; clientRoot=$clientRoot
    service=($serviceInfo | Select-Object Name,State,StartName,StartMode,PathName,ProcessId)
    processes=@(Get-Process FocusApp.Desktop,FocusApp.Agent,FocusApp.Service -ErrorAction SilentlyContinue | Select-Object Id,ProcessName,Path)
    components=@($components); databases=@($databases)
}
$parent = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($OutputFile))
[IO.Directory]::CreateDirectory($parent) | Out-Null
$report | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $OutputFile -Encoding utf8
Write-Output "Snapshot: $OutputFile"
Write-Output "Installed version: $($report.installedVersion); service: $($report.service.State); databases: $($databases.Count)"
foreach ($database in $databases) {
    Write-Output ("Database {0}: integrity={1}; nonempty tables={2}" -f $database.path,($database.contents.integrity -join ','),
        (($database.contents.tables | Where-Object count -GT 0 | ForEach-Object { '{0}:{1}' -f $_.name,$_.count }) -join ', '))
}
