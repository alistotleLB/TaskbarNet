; The code behind the look described in Look.nsh. Included after the pages, because it uses their controls.
; All places and sizes are in dialog units, which grow with the Windows text scaling, so the layout holds at
; 100% to 250%. A full-window page is 331 x 193 units (497 x 314 pixels at 100%).

Var LookDpi
Var LookBanner
Var LookBannerImage
Var LookIcon
Var LookIconImage
Var LookNameFont
Var LookBodyFont
Var LookHeadFont

; Unpacks the picture that was drawn for this screen's scaling as $PLUGINSDIR\<NAME>.bmp.
!macro LOOK_PICK NAME
  ${If} $LookDpi <= 96
    File "/oname=$PLUGINSDIR\${NAME}.bmp" "${ART}\${NAME}-100.bmp"
  ${ElseIf} $LookDpi <= 120
    File "/oname=$PLUGINSDIR\${NAME}.bmp" "${ART}\${NAME}-125.bmp"
  ${ElseIf} $LookDpi <= 144
    File "/oname=$PLUGINSDIR\${NAME}.bmp" "${ART}\${NAME}-150.bmp"
  ${ElseIf} $LookDpi <= 168
    File "/oname=$PLUGINSDIR\${NAME}.bmp" "${ART}\${NAME}-175.bmp"
  ${ElseIf} $LookDpi <= 192
    File "/oname=$PLUGINSDIR\${NAME}.bmp" "${ART}\${NAME}-200.bmp"
  ${Else}
    File "/oname=$PLUGINSDIR\${NAME}.bmp" "${ART}\${NAME}-250.bmp"
  ${EndIf}
!macroend

; Puts a control at a place given in dialog units of the page whose window is in $R1.
!macro LOOK_MOVE CONTROL X Y W H
  System::Call '*(i ${X}, i ${Y}, i ${W}, i ${H}) p .r9'
  System::Call 'user32::MapDialogRect(p $R1, p r9)'
  System::Call '*$9(i .r5, i .r6, i .r7, i .r8)'
  System::Free $9
  System::Call 'user32::SetWindowPos(p ${CONTROL}, p 0, i r5, i r6, i r7, i r8, i 0x14)'
!macroend

; A text label that is solid (NSIS makes its own labels see-through, which a picture of the window can miss).
; Leaves the new control on the stack, as the NSIS label macro does.
!macro LOOK_LABEL X Y W H WORDS
  nsDialogs::CreateControl ${__NSD_Label_CLASS} ${__NSD_Label_STYLE} 0 ${X} ${Y} ${W} ${H} "${WORDS}"
!macroend

; Once, when the window is made (installer and uninstaller): the graphite strip of the inner pages and the dark main button.
!macro LOOK_INIT UN
Function ${UN}LookInit
  InitPluginsDir
  System::Call 'user32::GetDpiForSystem() i .r0'
  IntOp $LookDpi $0 + 0
  ${If} $LookDpi < 96
    StrCpy $LookDpi 96
  ${EndIf}
  !insertmacro LOOK_PICK header
  SetBrandingImage /IMGID=1046 /RESIZETOFIT "$PLUGINSDIR\header.bmp"
  SetCtlColors $mui.Header.Background "" "1E2227"
  SetCtlColors $mui.Header.Text "FFFFFF" "1E2227"
  SetCtlColors $mui.Header.SubText "D5DBE1" "1E2227"
  ; Windows' own dark button style for the main button. Where Windows does not know it, the button stays ordinary.
  System::Call 'uxtheme::SetWindowTheme(p $mui.Button.Next, w "DarkMode_Explorer", p 0)'
FunctionEnd
!macroend
!insertmacro LOOK_INIT ""
!insertmacro LOOK_INIT "un."

; The top of the first and last page: the taskbar picture, the ice-blue line, the icon and the name.
; The heading and the sentences are made here as well (the page's own two are hidden by the callers): $R2 = the
; heading, $R3 = the sentences, $R4 = how tall the sentences may be (for example "46u").
Function LookPage
  !insertmacro LOOK_PICK banner
  !insertmacro LOOK_PICK icon
  ${NSD_CreateBitmap} 0u 0u 100% 68u ""
  Pop $LookBanner
  ${NSD_SetStretchedImage} $LookBanner "$PLUGINSDIR\banner.bmp" $LookBannerImage
  !insertmacro LOOK_LABEL 0u 68u 100% 2u ""
  Pop $0
  SetCtlColors $0 "" "9FD8FF"
  ${NSD_CreateBitmap} 11u 79u 37u 35u ""
  Pop $LookIcon
  ${NSD_SetStretchedImage} $LookIcon "$PLUGINSDIR\icon.bmp" $LookIconImage
  !insertmacro LOOK_LABEL 57u 87u 260u 18u "${APPNAME} ${VERSION}"
  Pop $0
  SetCtlColors $0 "1E2227" "FFFFFF"
  CreateFont $LookNameFont "Segoe UI" 14 700
  SendMessage $0 ${WM_SETFONT} $LookNameFont 0
  !insertmacro LOOK_LABEL 11u 123u 310u 15u "$R2"
  Pop $0
  SetCtlColors $0 "1E2227" "FFFFFF"
  CreateFont $LookHeadFont "Segoe UI" 13 700
  SendMessage $0 ${WM_SETFONT} $LookHeadFont 0
  !insertmacro LOOK_LABEL 11u 143u 310u $R4 "$R3"
  Pop $0
  SetCtlColors $0 "1E2227" "FFFFFF"
  CreateFont $LookBodyFont "Segoe UI" 10 400
  SendMessage $0 ${WM_SETFONT} $LookBodyFont 0
FunctionEnd

Function WelcomeLook
  StrCpy $R1 $mui.WelcomePage
  ShowWindow $mui.WelcomePage.Image ${SW_HIDE}
  ShowWindow $mui.WelcomePage.Title ${SW_HIDE}
  ShowWindow $mui.WelcomePage.Text ${SW_HIDE}
  StrCpy $R2 "${WORDS_WELCOME_TITLE}"
  StrCpy $R3 "${WORDS_WELCOME_TEXT}"
  StrCpy $R4 "11u"
  Call LookPage
  ; The second sentence is a label of its own, so the gap between the two is smaller than an empty line.
  !insertmacro LOOK_LABEL 11u 158u 310u 11u "${WORDS_WELCOME_TEXT2}"
  Pop $0
  SetCtlColors $0 "1E2227" "FFFFFF"
  SendMessage $0 ${WM_SETFONT} $LookBodyFont 0
FunctionEnd

Function FinishLook
  StrCpy $R1 $mui.FinishPage
  ShowWindow $mui.FinishPage.Image ${SW_HIDE}
  ShowWindow $mui.FinishPage.Title ${SW_HIDE}
  ShowWindow $mui.FinishPage.Text ${SW_HIDE}
  StrCpy $R2 "${WORDS_FINISH_TITLE}"
  StrCpy $R3 "${WORDS_FINISH_TEXT}"
  StrCpy $R4 "24u"
  Call LookPage
  !insertmacro LOOK_MOVE $mui.FinishPage.Run 11 172 200 12
  SendMessage $mui.FinishPage.Run ${WM_SETFONT} $LookBodyFont 0
FunctionEnd
