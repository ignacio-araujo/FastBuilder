@echo off
rem Compila FastBuilder.exe (.NET Framework 4.x, un solo archivo).
rem Necesita: el compilador Roslyn (Visual Studio 2017+ o Build Tools) y GeneXus X Ev3 instalado
rem (las tareas MSBuild propias se compilan contra sus dll; despues van embebidas dentro del .exe).
rem Uso: build.cmd ["carpeta de GeneXus X Ev3"]
setlocal
cd /d "%~dp0"

set "CSC="
for /f "delims=" %%i in ('dir /b /s "%ProgramFiles(x86)%\Microsoft Visual Studio\csc.exe" 2^>nul ^| findstr /i "\\Roslyn\\csc.exe"') do set "CSC=%%i"
if not defined CSC for /f "delims=" %%i in ('dir /b /s "%ProgramFiles%\Microsoft Visual Studio\csc.exe" 2^>nul ^| findstr /i "\\Roslyn\\csc.exe"') do set "CSC=%%i"
if not defined CSC ( echo No encontre el compilador Roslyn ^(csc.exe de Visual Studio / Build Tools^). & exit /b 1 )

set "GX=%~1"
if not defined GX for /d %%d in ("%ProgramFiles(x86)%\Artech\GeneXus\*") do if exist "%%d\Genexus.Tasks.targets" if exist "%%d\Artech.MsBuild.Common.dll" set "GX=%%d"
if not exist "%GX%\Artech.MsBuild.Common.dll" ( echo No encontre GeneXus X Ev3. Indicalo: build.cmd "C:\...\GeneXusXEv3" & exit /b 1 )

set "REF35=%ProgramFiles(x86)%\Reference Assemblies\Microsoft\Framework\v3.5\Microsoft.Build.Utilities.v3.5.dll"
set "FW35=%WINDIR%\assembly\GAC_MSIL\Microsoft.Build.Framework\3.5.0.0__b03f5f7f11d50a3a\Microsoft.Build.Framework.dll"
set "REF40=%ProgramFiles(x86)%\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.0\Microsoft.Build.Utilities.v4.0.dll"
if not exist "%REF40%" set "REF40=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\Microsoft.Build.Utilities.v4.0.dll"
set "FW40=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\Microsoft.Build.Framework.dll"

if not exist obj mkdir obj
echo Compilador: %CSC%
echo GeneXus:    %GX%

"%CSC%" /nologo /target:library /optimize+ /langversion:7.3 /out:obj\FastBuilder.Init.dll ^
  /r:"%REF40%" /r:"%FW40%" tasks\Init.cs || exit /b 1

"%CSC%" /nologo /target:library /optimize+ /langversion:7.3 /out:obj\FastBuilder.Tasks.dll ^
  /r:"%GX%\Artech.MsBuild.Common.dll" /r:"%GX%\Artech.Architecture.Common.dll" /r:"%GX%\Artech.Genexus.Common.dll" ^
  /r:"%GX%\Artech.Udm.Framework.dll" /r:"%GX%\Artech.Common.Framework.dll" /r:"%GX%\Artech.Common.dll" ^
  /r:"%GX%\Artech.Common.Properties.dll" /r:"%GX%\Artech.Common.Helpers.dll" ^
  /r:"%REF35%" /r:"%FW35%" tasks\BuildVarios.cs || exit /b 1

"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu /langversion:7.3 /out:FastBuilder.exe ^
  /resource:obj\FastBuilder.Init.dll,FastBuilder.Init.dll /resource:obj\FastBuilder.Tasks.dll,FastBuilder.Tasks.dll ^
  /r:System.dll /r:System.Core.dll /r:System.Data.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  /r:System.Xml.dll /r:System.Xml.Linq.dll /r:System.Management.dll ^
  src\*.cs || exit /b 1

echo Listo: %~dp0FastBuilder.exe
exit /b 0
