/*  MakeNightly64.nsi

    This file is part of the HandBrake source code.
    Homepage: <http://HandBrake.fr/>.
    It may be used under the terms of the GNU General Public License.

    Ethos Media Manager Nightly - Windows x64 installer for the SELF-CONTAINED package.
    The nightly build keeps its own product name, install folder and uninstall key, so it can live next to the
    release build (as upstream's HandBrake Nightly did).

    Build it from this folder (win/CS/HandBrake.Nsis.Installer) with NSIS 3.x - nothing needs to be
    copied into the publish folder first:

        makensis.exe /V2 MakeNightly64.nsi

    The files are taken from the self-contained publish output (PUBLISH_DIR below, relative to this
    script's folder). Every define can be overridden on the command line, e.g.

        makensis.exe /V2 /DPUBLISH_DIR="D:\out\publish" MakeNightly64.nsi

    Output: EthosMediaManager-Nightly-Setup.exe (OUT_FILE) in this folder.
*/

; ---------------------------------------------------------------- product ---------------------------------------------------------------
!ifndef PRODUCT_NAME
  !define PRODUCT_NAME "Ethos Media Manager Nightly"
!endif
!ifndef PRODUCT_NAME_SAFE
  !define PRODUCT_NAME_SAFE "EthosMediaManager Nightly"      ; folder / file-system-safe spelling
!endif
!ifndef EXE_NAME
  !define EXE_NAME "EthosMediaManager.exe"
!endif
!ifndef PUBLISH_DIR
  ; Default = dotnet publish win/CS/HandBrakeWPF/HandBrakeWPF.csproj -c Release -r win-x64 --self-contained true -p:PublishProfile=publish_x64
  ; (relative to this script; no trailing backslash)
  !define PUBLISH_DIR "..\HandBrakeWPF\bin\Release\net10.0-windows10.0.17763.0\win-x64\publish"
!endif
!ifndef LICENSE_FILE
  !define LICENSE_FILE "${PUBLISH_DIR}\doc\COPYING"  ; GPL v2 - the publish output carries the doc folder
!endif
!ifndef OUT_FILE
  !define OUT_FILE "EthosMediaManager-Nightly-Setup.exe"
!endif
!define PRODUCT_PUBLISHER "Ethos Media Manager"
; The nightly is not registered as the owner of EthosMediaManager.exe; this key only remembers its install folder.
!define PRODUCT_DIR_REGKEY "Software\Microsoft\Windows\CurrentVersion\App Paths\${PRODUCT_NAME}"
!define PRODUCT_UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${PRODUCT_NAME}"
!define PRODUCT_UNINST_ROOT_KEY "HKLM"

; ---------------------------------------------------------------- version ---------------------------------------------------------------
; The engine's version is a date string: "<UTC commit date of HEAD>-<short hash>-<branch>" and its build
; number is "<YYYYMMDD><00 release | 01 nightly>". VIProductVersion needs the numeric X.X.X.X form, so
; PRODUCT_VERSION_NUMBER is <year>.<month>.<day>.<1> of that commit date and PRODUCT_VERSION is the
; engine string verbatim (shown in Add/Remove Programs). Default: read from the engine that ships in
; this package (EthosMediaManagerCLI.exe --version). Override both with /D when needed:
;   makensis /DPRODUCT_VERSION="20261215001805-c6becff8c-master" /DPRODUCT_VERSION_NUMBER="2026.12.15.0" ...
!ifndef PRODUCT_VERSION_NUMBER
  !if /FileExists "${PUBLISH_DIR}\EthosMediaManagerCLI.exe"
    !define /redef EMM_VERSION_FILE "$%TEMP%\EthosMediaManager-installer-version.txt"
    !system 'del /q "${EMM_VERSION_FILE}"'
    ; Run the packaged engine; keep its version line ("Ethos Media Manager 20261215001805-c6becff8c-master").
    !system '"${PUBLISH_DIR}\EthosMediaManagerCLI.exe" --version | findstr /C:"Ethos Media Manager " > "${EMM_VERSION_FILE}"'
    !searchparse /file "${EMM_VERSION_FILE}" "Ethos Media Manager " EMM_VERSION_RAW
    !define PRODUCT_VERSION "${EMM_VERSION_RAW}"
    ; VIProductVersion must be X.X.X.X: <year>.<month>.<day>.1 from the version's commit date. !define /math is
    ; 32-bit, so the 14-digit date is reduced in two steps: strip the year (the compile year, or the year before
    ; when a build made on December 31 is packaged on January 1), then split what is left.
    !define /date EMM_YEAR "%Y"
    !define /math EMM_YEAR_PREV ${EMM_YEAR} - 1
    !searchparse /noerrors "${EMM_VERSION_RAW}" "${EMM_YEAR}" EMM_REST "-" EMM_HASH_BRANCH
    !ifdef EMM_REST
      !define EMM_VERSION_YEAR "${EMM_YEAR}"
    !else
      !searchparse "${EMM_VERSION_RAW}" "${EMM_YEAR_PREV}" EMM_REST "-" EMM_HASH_BRANCH
      !define EMM_VERSION_YEAR "${EMM_YEAR_PREV}"
    !endif
    !define /math EMM_MMDD ${EMM_REST} / 1000000
    !define /math EMM_VERSION_MONTH ${EMM_MMDD} / 100
    !define /math EMM_VERSION_DAY ${EMM_MMDD} % 100
    !define PRODUCT_VERSION_NUMBER "${EMM_VERSION_YEAR}.${EMM_VERSION_MONTH}.${EMM_VERSION_DAY}.1"
  !else
    !define /date PRODUCT_VERSION_NUMBER "%Y.%m.%d.1"   ; no engine next to the script: fall back to today's date
    !define PRODUCT_VERSION "built ${PRODUCT_VERSION_NUMBER}"
  !endif
!endif
!ifndef PRODUCT_VERSION
  !define PRODUCT_VERSION "${PRODUCT_VERSION_NUMBER}"
!endif
!echo "Installer: ${PRODUCT_NAME} version ${PRODUCT_VERSION} (${PRODUCT_VERSION_NUMBER}) from ${PUBLISH_DIR}"

; ---------------------------------------------------------------- sanity checks --------------------------------------------------------
; Refuse to build anything but the complete self-contained package (a framework-dependent or engine-less
; folder would install an app that cannot start on a clean PC).
!if /FileExists "${PUBLISH_DIR}\${EXE_NAME}"
!else
  !error "${EXE_NAME} not found in ${PUBLISH_DIR} - run the self-contained publish first (dotnet publish win/CS/HandBrakeWPF/HandBrakeWPF.csproj -c Release -r win-x64 --self-contained true -p:PublishProfile=publish_x64) or pass /DPUBLISH_DIR=<folder>"
!endif
!if /FileExists "${PUBLISH_DIR}\EthosMediaManager.Worker.exe"
!else
  !error "EthosMediaManager.Worker.exe not found in ${PUBLISH_DIR} - the GUI launches it from its own folder"
!endif
!if /FileExists "${PUBLISH_DIR}\hb.dll"
!else
  !error "hb.dll (the native engine) not found in ${PUBLISH_DIR} - the publish profile copies it from the libhb build"
!endif
!if /FileExists "${PUBLISH_DIR}\coreclr.dll"
!else
  !error "${PUBLISH_DIR} is not a self-contained publish (coreclr.dll missing) - the installer must not ship a framework-dependent build"
!endif
!if /FileExists "${LICENSE_FILE}"
!else
  !error "Licence text ${LICENSE_FILE} not found - the publish output must carry doc\COPYING (GPL v2)"
!endif

SetCompressor lzma
ManifestDPIAware true

; MUI 1.67 compatible ------
!include "MUI.nsh"
!include WinVer.nsh
!include LogicLib.nsh
!include x64.nsh

; MUI Settings
!define MUI_ABORTWARNING
!define MUI_ICON "EthosMediaManager.ico"
!define MUI_UNICON "EthosMediaManager.ico"
; GPL is not an EULA, no need to agree to it.
!define MUI_LICENSEPAGE_BUTTON $(^NextBtn)
!define MUI_LICENSEPAGE_TEXT_BOTTOM "You are now aware of your rights. Click Next to continue."

!define MUI_WELCOMEFINISHPAGE_BITMAP "InstallerBackground.bmp"
!define MUI_TEXT_WELCOME_INFO_TEXT "Setup will guide you through the installation of ${PRODUCT_NAME}.$\r$\n$\r$\nIt is recommended you close any running instances of ${PRODUCT_NAME} before running setup.$\r$\n$\r$\nWARNING: Before updating, please make sure that there are no pending encodes in the Queue. Please make sure you have backed up any presets and made a note of your settings.$\r$\n$\r$\nThis package includes the Microsoft .NET runtime - nothing else needs to be installed."
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_TEXT "Create desktop shortcut (all users)"
!define MUI_FINISHPAGE_RUN_FUNCTION "desktopShortcut"

; Welcome page
!insertmacro MUI_PAGE_WELCOME
; License page
!insertmacro MUI_PAGE_LICENSE "${LICENSE_FILE}"
; Directory page
!insertmacro MUI_PAGE_DIRECTORY
; Instfiles page
!insertmacro MUI_PAGE_INSTFILES
; Finish page
;!define MUI_FINISHPAGE_RUN "$INSTDIR\${EXE_NAME}"
!insertmacro MUI_PAGE_FINISH

; Uninstaller pages
!insertmacro MUI_UNPAGE_INSTFILES

; Language files
!insertmacro MUI_LANGUAGE "English"

; MUI end ------

Name "${PRODUCT_NAME}"
OutFile "${OUT_FILE}"
BrandingText "${PRODUCT_NAME}"
InstallDir "$PROGRAMFILES64\${PRODUCT_NAME_SAFE}"
InstallDirRegKey HKLM "${PRODUCT_DIR_REGKEY}" ""
ShowInstDetails show
ShowUnInstDetails show

; File properties of the installer (Explorer > Properties > Details). VIProductVersion must be X.X.X.X.
VIProductVersion "${PRODUCT_VERSION_NUMBER}"
VIAddVersionKey /LANG=1033 "ProductName" "${PRODUCT_NAME}"
VIAddVersionKey /LANG=1033 "FileDescription" "${PRODUCT_NAME} Setup"
VIAddVersionKey /LANG=1033 "CompanyName" "${PRODUCT_PUBLISHER}"
VIAddVersionKey /LANG=1033 "FileVersion" "${PRODUCT_VERSION_NUMBER}"
VIAddVersionKey /LANG=1033 "ProductVersion" "${PRODUCT_VERSION}"
VIAddVersionKey /LANG=1033 "LegalCopyright" "Copyright (C) 2003-2026 The HandBrake Team. ${PRODUCT_NAME} is based on HandBrake (https://handbrake.fr) and is licensed under the GNU General Public License v2."
VIAddVersionKey /LANG=1033 "OriginalFilename" "${OUT_FILE}"

Function .onInit

  ; For Silent Installs, Assume All Users
  IfSilent 0 +2
    SetShellVarContext all

  ; Begin Only allow one version
  System::Call 'kernel32::CreateMutexA(i 0, i 0, t "EthosMediaManagerInstallerMutex") i .r1 ?e'
  Pop $R0

  StrCmp $R0 0 +3
  MessageBox MB_OK|MB_ICONEXCLAMATION "The installer is already running." /SD IDOK
  Abort

  ; Detect if the installer is running on an unsupported version of windows.
  ${IfNot} ${AtLeastBuild} 10240
    MessageBox MB_OK "Windows 10 or later is required in order to run ${PRODUCT_NAME}."
    Quit
  ${EndIf}

  ${IfNot} ${RunningX64}
    MessageBox MB_OK "${PRODUCT_NAME} requires a 64bit version of Windows 10 or later to install. Your system has a 32bit version of Windows."
    Quit
  ${EndIf}

  ;Remove previous version
  ReadRegStr $R0 HKLM \
  "Software\Microsoft\Windows\CurrentVersion\Uninstall\${PRODUCT_NAME}" \
  "UninstallString"
  StrCmp $R0 "" done

  MessageBox MB_OKCANCEL|MB_ICONEXCLAMATION \
  "${PRODUCT_NAME} is already installed. $\n$\nClick `OK` to remove the \
  previous version or `Cancel` to continue." /SD IDOK \
  IDOK uninst
  goto done

 ;Run the uninstaller
  uninst:
   CopyFiles /SILENT /FILESONLY "$INSTDIR\uninst.exe" "$TEMP\uninstall-emm.exe"
   IfSilent +3
   ExecWait '"$TEMP\uninstall-emm.exe" _?=$INSTDIR'
   goto done
   ExecWait '"$TEMP\uninstall-emm.exe" _?=$INSTDIR /S'
  done:
FunctionEnd

Section "${PRODUCT_NAME}" SectionApp
  SetOutPath "$INSTDIR"
  SetOverwrite ifnewer
  SectionIn RO ; Read only, always installed

  ; The whole self-contained application folder: EthosMediaManager.exe, the worker process, the .NET
  ; runtime, the native engine (hb.dll + EthosMediaManagerCLI.exe), the deps/runtimeconfig files, the
  ; portable.ini template, the doc folder and every culture's satellite assemblies. No .pdb, no portable.ini.
  File /r /x "*.pdb" /x "portable.ini" "${PUBLISH_DIR}\*.*"

  ; Start Menu Shortcut for All users.
  SetShellVarContext all
  CreateDirectory "$SMPROGRAMS\${PRODUCT_NAME}"
  CreateShortCut "$SMPROGRAMS\${PRODUCT_NAME}\${PRODUCT_NAME}.lnk" "$INSTDIR\${EXE_NAME}"
SectionEnd

Section -AdditionalIcons
  CreateShortCut "$SMPROGRAMS\${PRODUCT_NAME}\Uninstall.lnk" "$INSTDIR\uninst.exe"
SectionEnd

Section -Post
  WriteUninstaller "$INSTDIR\uninst.exe"
  WriteRegStr HKLM "${PRODUCT_DIR_REGKEY}" "" "$INSTDIR\${EXE_NAME}"
  WriteRegStr ${PRODUCT_UNINST_ROOT_KEY} "${PRODUCT_UNINST_KEY}" "DisplayName" "$(^Name)"
  WriteRegStr ${PRODUCT_UNINST_ROOT_KEY} "${PRODUCT_UNINST_KEY}" "UninstallString" "$INSTDIR\uninst.exe"
  WriteRegStr ${PRODUCT_UNINST_ROOT_KEY} "${PRODUCT_UNINST_KEY}" "DisplayIcon" "$INSTDIR\${EXE_NAME}"
  WriteRegStr ${PRODUCT_UNINST_ROOT_KEY} "${PRODUCT_UNINST_KEY}" "DisplayVersion" "${PRODUCT_VERSION}"
  WriteRegStr ${PRODUCT_UNINST_ROOT_KEY} "${PRODUCT_UNINST_KEY}" "Publisher" "${PRODUCT_PUBLISHER}"
  WriteRegStr ${PRODUCT_UNINST_ROOT_KEY} "${PRODUCT_UNINST_KEY}" "InstallLocation" "$INSTDIR"
SectionEnd

Function un.onUninstSuccess
  HideWindow
  MessageBox MB_ICONINFORMATION|MB_OK "$(^Name) was successfully removed from your computer." /SD IDOK
FunctionEnd

Function un.onInit

  ; For Silent Installs, Assume All Users
  IfSilent 0 +2
    SetShellVarContext all

  MessageBox MB_ICONQUESTION|MB_YESNO|MB_DEFBUTTON2 "Are you sure you want to completely remove $(^Name) and all of its components?" /SD IDYES IDYES +2
  Abort
FunctionEnd

Section Uninstall
  Delete "$INSTDIR\uninst.exe"

  ; The self-contained layout is ~500 files in ~30 culture subfolders: remove the application folder.
  RMDir /r "$INSTDIR"

  SetShellVarContext all
  Delete "$SMPROGRAMS\${PRODUCT_NAME}\Uninstall.lnk"
  Delete "$SMPROGRAMS\${PRODUCT_NAME}\${PRODUCT_NAME}.lnk"
  RMDir  "$SMPROGRAMS\${PRODUCT_NAME}"
  Delete "$DESKTOP\${PRODUCT_NAME}.lnk"

  DeleteRegKey ${PRODUCT_UNINST_ROOT_KEY} "${PRODUCT_UNINST_KEY}"
  DeleteRegKey HKLM "${PRODUCT_DIR_REGKEY}"

  SetAutoClose true
SectionEnd

Function "desktopShortcut"
    SetShellVarContext all
    CreateShortCut "$DESKTOP\${PRODUCT_NAME}.lnk" "$INSTDIR\${EXE_NAME}"
FunctionEnd
