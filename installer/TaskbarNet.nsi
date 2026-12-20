; TaskbarNet installer (NSIS, Modern UI 2). Built by Build.ps1, never by hand:
;   makensis /DVERSION=1.2.0 /DEXE=<TaskbarNet.exe> /DROOT=<project folder> /DART=<folder of pictures> /DOUTFILE=<result> [/DTESTID] TaskbarNet.nsi
;
; What it does, and why:
;   - Always installs to "Program Files\TaskbarNet". There is no folder page and no "for me / all users" page.
;     Windows protects Program Files, so no other program can replace the app; that is what makes "Start with
;     Windows > As administrator" safe. A folder given on the command line (/D=) is ignored.
;   - Closes a running TaskbarNet first (with the app's own --exit, never by killing a program by name).
;   - "TaskbarNet-Setup.exe /S /update" is how the app updates itself: no windows, then the app is started again.
;   - /DTESTID builds a test installer with its own identity that installs without administrator rights into the
;     folder given with /D=. It exists so a real install, update and uninstall can be tried beside the real app.

Unicode true
ManifestDPIAware true
SetCompressor /SOLID lzma

!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"

!define APPNAME "TaskbarNet"
!define PUBLISHER "Ali Chehade Farhat"
!define WEBPAGE "https://github.com/alistotleLB/TaskbarNet"
!ifdef TESTID
  !define APPID "TaskbarNetTest"
  !define SHOWNAME "TaskbarNet (test build)"
  RequestExecutionLevel user
  InstallDir ""
  InstallDirRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\TaskbarNetTest" "InstallLocation"   ; an update goes where the test copy already is
!else
  !define APPID "TaskbarNet"
  !define SHOWNAME "TaskbarNet"
  RequestExecutionLevel admin
  InstallDir "$PROGRAMFILES64\${APPNAME}"
!endif
!define UNINSTKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPID}"

Name "${APPNAME}"
Caption "${APPNAME} Setup"
UninstallCaption "Remove ${APPNAME}"
OutFile "${OUTFILE}"
BrandingText " "
ShowInstDetails nevershow
ShowUninstDetails nevershow
AllowRootDirInstall false

; The app checks these before it runs a downloaded installer: the name must be TaskbarNet and the version the one announced.
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "${APPNAME}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "FileDescription" "${APPNAME} Setup"
VIAddVersionKey "CompanyName" "${PUBLISHER}"
VIAddVersionKey "LegalCopyright" "Copyright © 2026 ${PUBLISHER}"
!ifdef TESTID
  VIAddVersionKey "Comments" "Test build. Never publish."
!endif

; ---- Look (the pictures are drawn by the app: TaskbarNet.exe --make-installer-art) ----
!define MUI_ICON "${ROOT}\TaskbarNet.ico"
!define MUI_UNICON "${ROOT}\TaskbarNet.ico"
!include "${ROOT}\installer\Look.nsh"

; ---- Words ----
!define WORDS_WELCOME_TITLE "Install ${APPNAME}"
!define MUI_WELCOMEPAGE_TITLE "${WORDS_WELCOME_TITLE}"
!define WORDS_WELCOME_TEXT "A tiny meter for your taskbar: internet speed, CPU, GPU, RAM and VRAM."
!define WORDS_WELCOME_TEXT2 "It goes in its own folder in Program Files."
!define MUI_WELCOMEPAGE_TEXT "${WORDS_WELCOME_TEXT}$\r$\n$\r$\n${WORDS_WELCOME_TEXT2}"
!define WORDS_FINISH_TITLE "${APPNAME} is installed"
!define MUI_FINISHPAGE_TITLE "${WORDS_FINISH_TITLE}"
!define WORDS_FINISH_TEXT "Look for two rows of numbers on your taskbar, next to the clock. Right-click them for the menu."
!define MUI_FINISHPAGE_TEXT "${WORDS_FINISH_TEXT}"
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_TEXT "Open ${APPNAME}"
!define MUI_FINISHPAGE_RUN_FUNCTION LaunchApp
!define MUI_UNCONFIRMPAGE_TEXT_TOP "${APPNAME} will be removed from this PC. Your settings stay, in case you install it again."

!define MUI_PAGE_CUSTOMFUNCTION_SHOW WelcomeLook
!insertmacro MUI_PAGE_WELCOME
!define MUI_PAGE_HEADER_TEXT "Installing ${APPNAME}"
!define MUI_PAGE_HEADER_SUBTEXT "This takes a few seconds."
!define MUI_INSTFILESPAGE_FINISHHEADER_TEXT "${APPNAME} is installed"
!define MUI_INSTFILESPAGE_FINISHHEADER_SUBTEXT " "
!define MUI_INSTFILESPAGE_ABORTHEADER_TEXT "${APPNAME} was not installed"
!define MUI_INSTFILESPAGE_ABORTHEADER_SUBTEXT "You can close this window and try again."
!insertmacro MUI_PAGE_INSTFILES
!define MUI_PAGE_CUSTOMFUNCTION_SHOW FinishLook
!insertmacro MUI_PAGE_FINISH
!define MUI_PAGE_HEADER_TEXT "Remove ${APPNAME}"
!define MUI_PAGE_HEADER_SUBTEXT "Your settings are kept."
!insertmacro MUI_UNPAGE_CONFIRM
!define MUI_PAGE_HEADER_TEXT "Removing ${APPNAME}"
!define MUI_PAGE_HEADER_SUBTEXT "This takes a few seconds."
!define MUI_INSTFILESPAGE_FINISHHEADER_TEXT "${APPNAME} was removed"
!define MUI_INSTFILESPAGE_FINISHHEADER_SUBTEXT "Your settings are kept."
!undef MUI_INSTFILESPAGE_ABORTHEADER_TEXT      ; Modern UI keeps these two from the install page
!undef MUI_INSTFILESPAGE_ABORTHEADER_SUBTEXT
!define MUI_INSTFILESPAGE_ABORTHEADER_TEXT "${APPNAME} was not removed"
!define MUI_INSTFILESPAGE_ABORTHEADER_SUBTEXT "Close ${APPNAME} and try again."
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"
!include "${ROOT}\installer\LookPages.nsh"

; Closes every running TaskbarNet with the app's own switch, then waits until its file can be replaced.
; Leaves "ok" or "busy" on the stack.
!macro CloseAppBody
  StrCpy $R1 0
  IfFileExists "$INSTDIR\TaskbarNet.exe" 0 free
  ExecWait '"$INSTDIR\TaskbarNet.exe" --exit'
  again:
    ClearErrors
    FileOpen $R0 "$INSTDIR\TaskbarNet.exe" a
    IfErrors 0 opened
    IntOp $R1 $R1 + 1
    IntCmp $R1 60 stuck
    Sleep 250
    Goto again
  opened:
    FileClose $R0
  free:
    Push "ok"
    Goto closed
  stuck:
    Push "busy"
  closed:
!macroend
Function CloseApp
  !insertmacro CloseAppBody
FunctionEnd
Function un.CloseApp
  !insertmacro CloseAppBody
FunctionEnd

; Starts the app as the person using the PC, never with the installer's administrator rights: through the
; "start as administrator" task when that is set up (it is that person's own choice), otherwise through Explorer.
Function LaunchApp
  !ifdef TESTID
    ; A test installer has no administrator rights to shed, and a test must stay inside whatever started it
    ; (a sandboxed test runner keeps its own registry; a copy started through Explorer would not see it).
    Exec '"$INSTDIR\TaskbarNet.exe"'
  !else
    ; Windows' own schtasks.exe by its full path: started by name only, Windows would look first in this installer's
    ; own folder (Downloads, or the update folder), where any program could have put a program of that name.
    ; Each person has their own task, "TaskbarNet (name)" (see Meter.TaskName).
    ReadEnvStr $R2 USERNAME   ; read when the installer runs ($%...% would be the name of whoever built it)
    nsExec::Exec '"$SYSDIR\schtasks.exe" /Query /TN "${APPID} ($R2)"'
    Pop $0
    ${If} $0 == "0"
      nsExec::Exec '"$SYSDIR\schtasks.exe" /Run /TN "${APPID} ($R2)"'
      Pop $0
    ${EndIf}
    ${If} $0 != "0"   ; no such task, or it could not be started (switched off, for example)
      Exec '"$WINDIR\explorer.exe" "$INSTDIR\TaskbarNet.exe"'
    ${EndIf}
  !endif
FunctionEnd

Var Update   ; "1" when started by the app itself as "/S /update"

Function .onInit
  StrCpy $Update "0"
  ${GetParameters} $R0
  ClearErrors
  ${GetOptions} $R0 "/update" $R1
  ${IfNot} ${Errors}
    StrCpy $Update "1"
  ${EndIf}
  !ifdef TESTID
    ${If} $INSTDIR == ""
      SetErrorLevel 3   ; a test installer only installs where it is told to (/D=)
      Quit
    ${EndIf}
  !else
    StrCpy $INSTDIR "$PROGRAMFILES64\${APPNAME}"
    SetShellVarContext all
    SetRegView 64
  !endif
FunctionEnd

Section "Install"
  ; One plain line above the progress bar, in place of NSIS' running commentary of file names and commands.
  SetDetailsPrint textonly
  DetailPrint "Copying ${APPNAME} to this PC..."
  SetDetailsPrint none
  SetOutPath "$INSTDIR"
  retry:
  ; The new version's own --exit first: up to 1.3.2 the installed copy could miss a meter that Windows had lifted into
  ; the Start menu's layer. It runs from the install folder, not the temp folder, because it has administrator rights.
  File "/oname=TaskbarNet-close.exe" "${EXE}"
  ExecWait '"$INSTDIR\TaskbarNet-close.exe" --exit'
  Delete "$INSTDIR\TaskbarNet-close.exe"
  Call CloseApp
  Pop $0
  ${If} $0 == "busy"
    ${IfNot} ${Silent}
      MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "${APPNAME} is still running. Right-click the meter and choose Exit, then choose Retry." IDRETRY retry
    ${EndIf}
    ; "Restart to update" has already closed the meter: start it again before giving up, so the person is never left
    ; without it. Its About still offers the update.
    ${If} $Update == "1"
      Call LaunchApp
    ${EndIf}
    SetErrorLevel 2
    Abort "${APPNAME} is still running."
  ${EndIf}
  SetOverwrite on
  File "/oname=TaskbarNet.exe" "${EXE}"
  File "/oname=LICENSE.txt" "${ROOT}\LICENSE"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  ; A copy running from somewhere else (a portable one) would stop the installed one from starting: close it too.
  ExecWait '"$INSTDIR\TaskbarNet.exe" --exit'

  WriteRegStr SHCTX "${UNINSTKEY}" "DisplayName" "${SHOWNAME}"
  WriteRegStr SHCTX "${UNINSTKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr SHCTX "${UNINSTKEY}" "Publisher" "${PUBLISHER}"
  WriteRegStr SHCTX "${UNINSTKEY}" "DisplayIcon" "$INSTDIR\TaskbarNet.exe"
  WriteRegStr SHCTX "${UNINSTKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr SHCTX "${UNINSTKEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr SHCTX "${UNINSTKEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegStr SHCTX "${UNINSTKEY}" "URLInfoAbout" "${WEBPAGE}"
  WriteRegDWORD SHCTX "${UNINSTKEY}" "NoModify" 1
  WriteRegDWORD SHCTX "${UNINSTKEY}" "NoRepair" 1
  WriteRegDWORD SHCTX "${UNINSTKEY}" "EstimatedSize" 400
  CreateShortcut "$SMPROGRAMS\${SHOWNAME}.lnk" "$INSTDIR\TaskbarNet.exe"

  ; If Start with Windows was set up for a copy somewhere else, the installed copy takes it over (see Install.AfterInstall).
  ExecWait '"$INSTDIR\TaskbarNet.exe" --installed'

  ${If} $Update == "1"
    Call LaunchApp
  ${EndIf}
SectionEnd

Function un.onInit
  !ifndef TESTID
    SetShellVarContext all
    SetRegView 64
    ; Only ever the real install: the folder in Program Files that the installer recorded. A copy of this
    ; uninstaller started from anywhere else, or told to use another folder, does nothing.
    StrCpy $INSTDIR "$PROGRAMFILES64\${APPNAME}"
    ReadRegStr $R0 HKLM "${UNINSTKEY}" "InstallLocation"
    ${If} $R0 != $INSTDIR
      SetErrorLevel 3
      Quit
    ${EndIf}
  !endif
FunctionEnd

Section "Uninstall"
  SetDetailsPrint textonly
  DetailPrint "Removing ${APPNAME} from this PC..."
  SetDetailsPrint none
  retry:
  Call un.CloseApp
  Pop $0
  ${If} $0 == "busy"
    ${IfNot} ${Silent}
      MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "${APPNAME} is still running. Right-click the meter and choose Exit, then choose Retry." IDRETRY retry
    ${EndIf}
    SetErrorLevel 2
    Abort "${APPNAME} is still running."
  ${EndIf}
  ; Start with Windows, in both its forms: every person's sign-in task for this copy (the app removes them, by the
  ; full path of Windows' own schtasks.exe), and this person's startup entry. Done only now that the app is known to
  ; be closed and its file free (CloseApp above), so a removal that fails leaves Start with Windows as it was.
  ExecWait '"$INSTDIR\TaskbarNet.exe" --remove-tasks'
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "${APPID}"

  Delete "$INSTDIR\TaskbarNet.exe"
  ${If} ${FileExists} "$INSTDIR\TaskbarNet.exe"
    ; Still there (in use again, or it could not be deleted): stop, and leave Windows' record so it can be tried again.
    SetErrorLevel 2
    Abort "${APPNAME} could not be removed."
  ${EndIf}
  Delete "$SMPROGRAMS\${SHOWNAME}.lnk"
  Delete "$INSTDIR\LICENSE.txt"
  ; The settings are kept, as the page says: those in %APPDATA%, and those an administrator-run meter saved here
  ; (settings-<account>.xml, and settings.xml from before 1.3.1). A reinstall finds them again. Only what is
  ; never needed again goes.
  Delete "$INSTDIR\settings*.tmp"
  Delete "$INSTDIR\errors.log"
  Delete "$INSTDIR\data-use*.xml"   ; which apps used how much data, per day: not a setting, so it goes
  Delete "$INSTDIR\data-use*.tmp"
  Delete "$INSTDIR\${APPID}-task.xml"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir /r "$INSTDIR\update"
  RMDir "$INSTDIR"   ; only if empty: nothing that the installer or the app did not put there is ever deleted
  DeleteRegKey SHCTX "${UNINSTKEY}"

  ; A downloaded update of the person removing the app. This runs with administrator rights in a folder that other
  ; programs control, so it removes one kind of file by name and empty folders, and never a whole folder tree.
  SetShellVarContext current
  Delete "$APPDATA\${APPID}\data-use.xml"
  Delete "$APPDATA\${APPID}\data-use.xml.tmp"
  Delete "$LOCALAPPDATA\${APPID}\update\TaskbarNet-Setup-*"
  RMDir "$LOCALAPPDATA\${APPID}\update"
  RMDir "$LOCALAPPDATA\${APPID}"
SectionEnd
