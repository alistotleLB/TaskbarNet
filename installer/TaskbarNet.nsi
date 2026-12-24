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

; Starts the app as the person using the PC, never with the installer's administrator rights, and looks whether it came
; (see Install.Launch in the app). The installed program is the new version here, so it knows the switch.
Function LaunchApp
  Exec '"$INSTDIR\TaskbarNet.exe" --launch'
FunctionEnd

; One installation or removal at a time on this PC, whoever started it: they use the same file names.
!macro OneAtATime
  System::Call 'kernel32::CreateMutexW(p 0, i 1, w "Global\${APPID}-setup") p .r1 ?e'
  Pop $R2
  ${If} $1 = 0
  ${OrIf} $R2 = 183   ; it exists already
    ${IfNot} ${Silent}
      MessageBox MB_OK|MB_ICONINFORMATION "${APPNAME} is already being installed or removed. Wait until that is done."
    ${EndIf}
    SetErrorLevel 4
    Quit
  ${EndIf}
!macroend

Var Update   ; "1" when started by the app itself as "/S /update"
Var Was      ; "1" = a meter ran before this installation closed it
Var Fresh    ; "1" = nothing was installed before
Var Swapped  ; "1" from the moment the installed program has been set aside until the new one is complete

; An installation that stops half-way, for whatever reason (a full disk ends the section by itself): the version that was
; there comes back, and so does its meter when "Restart to update" had closed it. Its About still offers the update.
Function .onInstFailed
  SetErrorLevel 2
  Delete "$INSTDIR\TaskbarNet.new.exe"
  Delete "$INSTDIR\Uninstall.new.exe"
  ${If} $Swapped == "1"
    ; A virus scanner may be looking at the new file: try for ten seconds. If it can't be done, the old file stays beside it.
    StrCpy $1 0
    ${Do}
      Delete "$INSTDIR\TaskbarNet.exe"
      ClearErrors
      Rename "$INSTDIR\TaskbarNet.old.exe" "$INSTDIR\TaskbarNet.exe"
      ${IfNot} ${Errors}
        ${ExitDo}
      ${EndIf}
      Sleep 500
      IntOp $1 $1 + 1
    ${LoopUntil} $1 >= 20
  ${EndIf}
  ${If} $Fresh == "1"
    ; Nothing was installed before, so nothing stays.
    Delete "$INSTDIR\TaskbarNet.exe"
    DeleteRegKey SHCTX "${UNINSTKEY}"
  ${EndIf}
  ${If} $Update == "1"
    StrCpy $Was "1"
  ${EndIf}
  ${If} $Was == "1"
  ${AndIf} ${FileExists} "$INSTDIR\TaskbarNet.exe"
    ; The version that came back may be too old for --launch (it would take it for an ordinary start, with this
    ; installer's rights), so the new version's helper does it.
    ${If} ${FileExists} "$INSTDIR\TaskbarNet-close.exe"
      ClearErrors
      ExecWait '"$INSTDIR\TaskbarNet-close.exe" --launch'
      ${If} ${Errors}   ; the helper itself is incomplete
        Exec '"$WINDIR\explorer.exe" "$INSTDIR\TaskbarNet.exe"'
      ${EndIf}
    ${Else}
      Exec '"$WINDIR\explorer.exe" "$INSTDIR\TaskbarNet.exe"'
    ${EndIf}
  ${EndIf}
  Delete "$INSTDIR\TaskbarNet-close.exe"
  ${If} $Fresh == "1"
    SetOutPath "$TEMP"
    RMDir "$INSTDIR"   ; only if empty
  ${EndIf}
FunctionEnd

Function .onInit
  StrCpy $Update "0"
  StrCpy $Swapped "0"
  StrCpy $Was "0"
  StrCpy $Fresh "0"
  !insertmacro OneAtATime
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
  ; An installation that was cut off between the two names (the power went): the program that was there comes back first.
  ${If} ${FileExists} "$INSTDIR\TaskbarNet.old.exe"
  ${AndIfNot} ${FileExists} "$INSTDIR\TaskbarNet.exe"
    Rename "$INSTDIR\TaskbarNet.old.exe" "$INSTDIR\TaskbarNet.exe"
  ${EndIf}
  ; The new version's own --exit first: up to 1.3.2 the installed copy could miss a meter that Windows had lifted into
  ; the Start menu's layer. It runs from the install folder, not the temp folder, because it has administrator rights.
  ; It stays until the end: if something fails, it starts the meter again (.onInstFailed).
  ${If} ${FileExists} "$INSTDIR\Uninstall.exe.old"
  ${AndIfNot} ${FileExists} "$INSTDIR\Uninstall.exe"
    Rename "$INSTDIR\Uninstall.exe.old" "$INSTDIR\Uninstall.exe"
  ${EndIf}
  ReadRegStr $R7 SHCTX "${UNINSTKEY}" "UninstallString"
  File "/oname=TaskbarNet-close.exe" "${EXE}"
  StrCpy $0 0
  ExecWait '"$INSTDIR\TaskbarNet-close.exe" --running' $0
  ${If} $0 = 1
    StrCpy $Was "1"
  ${EndIf}
  retry:
  ExecWait '"$INSTDIR\TaskbarNet-close.exe" --exit'
  Call CloseApp
  Pop $0
  ${If} $0 == "busy"
    ${IfNot} ${Silent}
      MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "${APPNAME} is still running. Right-click the meter and choose Exit, then choose Retry.$\r$\n$\r$\nIf someone else is also signed in to this PC, it may be running there." IDRETRY retry
    ${EndIf}
    Abort "${APPNAME} is still running."
  ${EndIf}
  ; Everything new is written beside the old first, and only a complete copy takes its place. Each step is looked at: the
  ; version in Windows' record is written last, so it never names a version that isn't there.
  SetOverwrite try
  ClearErrors
  File "/oname=TaskbarNet.new.exe" "${EXE}"
  WriteUninstaller "$INSTDIR\Uninstall.new.exe"
  ${If} ${Errors}
    Abort "The new version could not be copied."
  ${EndIf}
  ${If} ${FileExists} "$INSTDIR\TaskbarNet.exe"
    Delete "$INSTDIR\TaskbarNet.old.exe"
    ClearErrors
    Rename "$INSTDIR\TaskbarNet.exe" "$INSTDIR\TaskbarNet.old.exe"
    ${If} ${Errors}
      Abort "The version that is there could not be replaced."
    ${EndIf}
    StrCpy $Swapped "1"
  ${ElseIf} $R7 == ""
    StrCpy $Fresh "1"
  ${EndIf}
  ClearErrors
  Rename "$INSTDIR\TaskbarNet.new.exe" "$INSTDIR\TaskbarNet.exe"
  ${If} ${Errors}
    Abort "The new version could not be put in place."
  ${EndIf}
  ; A copy running from somewhere else (a portable one) would stop the installed one from starting: close it too.
  ExecWait '"$INSTDIR\TaskbarNet.exe" --exit'

  StrCpy $R5 "0"   ; "1" = the old uninstaller is set aside
  StrCpy $R6 "0"   ; "1" = something could not be written
  ClearErrors
  WriteRegStr SHCTX "${UNINSTKEY}" "DisplayName" "${SHOWNAME}"
  WriteRegStr SHCTX "${UNINSTKEY}" "Publisher" "${PUBLISHER}"
  WriteRegStr SHCTX "${UNINSTKEY}" "DisplayIcon" "$INSTDIR\TaskbarNet.exe"
  WriteRegStr SHCTX "${UNINSTKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr SHCTX "${UNINSTKEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr SHCTX "${UNINSTKEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegStr SHCTX "${UNINSTKEY}" "URLInfoAbout" "${WEBPAGE}"
  WriteRegDWORD SHCTX "${UNINSTKEY}" "NoModify" 1
  WriteRegDWORD SHCTX "${UNINSTKEY}" "NoRepair" 1
  WriteRegDWORD SHCTX "${UNINSTKEY}" "EstimatedSize" 400
  ${If} ${Errors}
    StrCpy $R6 "1"
  ${EndIf}
  Delete "$INSTDIR\Uninstall.exe.old"
  ${If} ${FileExists} "$INSTDIR\Uninstall.exe"
    ClearErrors
    Rename "$INSTDIR\Uninstall.exe" "$INSTDIR\Uninstall.exe.old"
    ${If} ${Errors}
      StrCpy $R6 "1"
    ${Else}
      StrCpy $R5 "1"
    ${EndIf}
  ${EndIf}
  ${If} $R6 == "0"
    ClearErrors
    Rename "$INSTDIR\Uninstall.new.exe" "$INSTDIR\Uninstall.exe"
    ${IfNot} ${Errors}
      WriteRegStr SHCTX "${UNINSTKEY}" "DisplayVersion" "${VERSION}"
    ${EndIf}
    ${If} ${Errors}
      StrCpy $R6 "1"
    ${EndIf}
  ${EndIf}
  ${If} $R6 == "1"
    ${If} $R5 == "1"
      Delete "$INSTDIR\Uninstall.exe"
      Rename "$INSTDIR\Uninstall.exe.old" "$INSTDIR\Uninstall.exe"
    ${EndIf}
    Abort "Windows' record of the new version could not be written."
  ${EndIf}
  StrCpy $Fresh "0"
  StrCpy $Swapped "0"   ; from here on the new version is the one that is installed
  Delete /REBOOTOK "$INSTDIR\TaskbarNet.old.exe"
  Delete "$INSTDIR\Uninstall.exe.old"
  Delete "$INSTDIR\TaskbarNet-close.exe"
  ; Nice to have, and no reason to go back to the old version.
  File "/oname=LICENSE.txt" "${ROOT}\LICENSE"
  CreateShortcut "$SMPROGRAMS\${SHOWNAME}.lnk" "$INSTDIR\TaskbarNet.exe"

  ; If Start with Windows was set up for a copy somewhere else, the installed copy takes it over (see Install.AfterInstall).
  ExecWait '"$INSTDIR\TaskbarNet.exe" --installed'

  ${If} $Update == "1"
    Call LaunchApp
  ${EndIf}
SectionEnd

Function un.onInit
  !insertmacro OneAtATime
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
      MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "${APPNAME} is still running. Right-click the meter and choose Exit, then choose Retry.$\r$\n$\r$\nIf someone else is also signed in to this PC, it may be running there." IDRETRY retry
    ${EndIf}
    SetErrorLevel 2
    Abort "${APPNAME} is still running."
  ${EndIf}
  ; The program gets another name first. If Windows refuses that, nothing has been changed yet and it can be tried again.
  ; Without the program under its own name, an earlier removal stopped half-way: this one goes on from there.
  ${If} ${FileExists} "$INSTDIR\TaskbarNet.exe"
    Delete "$INSTDIR\TaskbarNet-remove.exe"
    ClearErrors
    Rename "$INSTDIR\TaskbarNet.exe" "$INSTDIR\TaskbarNet-remove.exe"
    ${If} ${Errors}
      SetErrorLevel 2
      Abort "${APPNAME} could not be removed."
    ${EndIf}
  ${ElseIf} ${FileExists} "$INSTDIR\TaskbarNet-remove.exe"
    ExecWait '"$INSTDIR\TaskbarNet-remove.exe" --exit'   ; a meter can still be running from it
  ${EndIf}
  ; Start with Windows, in both its forms (every person's sign-in task for this copy, and the startup entry of the person
  ; signed in), and what is never needed again in that person's own folders: today's data per app and a downloaded update.
  ; The app does it (Install.Leave): those folders are controlled by other programs, and this runs with administrator rights.
  StrCpy $0 1
  ExecWait '"$INSTDIR\TaskbarNet-remove.exe" --uninstall' $0
  ${If} $0 != 0
  ${AndIfNot} ${Silent}
    MessageBox MB_OK|MB_ICONINFORMATION "Windows kept a sign-in task for ${APPNAME}. It does nothing once ${APPNAME} is gone. You can delete it in Windows' Task Scheduler."
  ${EndIf}
  ; It has only just ended, and a virus scanner may still be looking at it: try for five seconds.
  StrCpy $1 0
  ${Do}
    ClearErrors
    Delete "$INSTDIR\TaskbarNet-remove.exe"
    ${IfNot} ${Errors}
      ${ExitDo}
    ${EndIf}
    Sleep 250
    IntOp $1 $1 + 1
  ${LoopUntil} $1 >= 20
  Delete /REBOOTOK "$INSTDIR\TaskbarNet-remove.exe"
  Delete "$SMPROGRAMS\${SHOWNAME}.lnk"
  Delete "$INSTDIR\LICENSE.txt"
  ; The settings are kept, as the page says: those in %APPDATA%, and those an administrator-run meter saved here
  ; (settings-<account>.xml, and settings.xml from before 1.3.1). A reinstall finds them again. Only what is
  ; never needed again goes.
  Delete "$INSTDIR\settings*.tmp"
  Delete "$INSTDIR\errors.log"
  Delete "$INSTDIR\data-use*.xml"   ; which apps used how much data, per day: not a setting, so it goes
  Delete "$INSTDIR\data-use*.tmp"
  Delete "$INSTDIR\${APPID}-task*.xml"
  Delete "$INSTDIR\TaskbarNet.old.exe"
  Delete "$INSTDIR\TaskbarNet.new.exe"
  Delete "$INSTDIR\TaskbarNet-close.exe"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir /r "$INSTDIR\update"
  RMDir "$INSTDIR"   ; only if empty: nothing that the installer or the app did not put there is ever deleted
  DeleteRegKey SHCTX "${UNINSTKEY}"
SectionEnd
