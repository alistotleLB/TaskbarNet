; How the installer looks: "On your taskbar", the look Ali chose on 3 December 2026.
;   First and last page: a light Windows page. Across its top, a close-up of a dark taskbar with the meter on it
;   and a thin ice-blue line under it; below, the icon and name, a heading and two sentences.
;   "Installing" and "Remove" pages: a graphite strip across the top with white words and the icon.
;   The main button (Install, Finish) is dark; Cancel and Back are ordinary Windows buttons.
; Colours: graphite 1E2227, ice blue 9FD8FF; coral FF5A4D appears only inside the icon.
; The pictures are drawn by the app itself (TaskbarNet.exe --make-installer-art, class InstallerArt), once per
; Windows scaling. This file sets the Modern UI switches; LookPages.nsh has the code that arranges the pages.

!define MUI_BGCOLOR "FFFFFF"
!define MUI_TEXTCOLOR "1E2227"
!define MUI_HEADERIMAGE
!define MUI_HEADERIMAGE_RIGHT
!define MUI_HEADERIMAGE_BITMAP "${ART}\header-100.bmp"
!define MUI_HEADERIMAGE_UNBITMAP "${ART}\header-100.bmp"
!define MUI_CUSTOMFUNCTION_GUIINIT LookInit
!define MUI_CUSTOMFUNCTION_UNGUIINIT un.LookInit
