Unicode true
!include "MUI2.nsh"

!ifndef PRODUCT_VERSION
  !define PRODUCT_VERSION "0.1.0"
!endif

Name "Network Diagnostics Studio ${PRODUCT_VERSION}"
OutFile "artifacts\NetworkDiagnosticsStudio-win-x64-Setup.exe"
InstallDir "$LOCALAPPDATA\Programs\Network Diagnostics Studio"
RequestExecutionLevel user
SetCompressor /SOLID zlib

!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_NOAUTOCLOSE
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"

Function .onInit
  SetRegView 64
  StrCpy $INSTDIR "$LOCALAPPDATA\Programs\Network Diagnostics Studio"
  IfFileExists "$INSTDIR\NetworkDiagnosticsStudio.exe" installPathIsProduct
  IfFileExists "$INSTDIR\*.*" 0 installPathIsSafe
  MessageBox MB_ICONSTOP|MB_OK "The application folder already exists and is not a Network Diagnostics Studio installation."
  Abort
installPathIsProduct:
installPathIsSafe:
FunctionEnd

Function un.onInit
  SetRegView 64
  StrCpy $INSTDIR "$LOCALAPPDATA\Programs\Network Diagnostics Studio"
  ReadRegStr $0 HKCU "Software\Network Diagnostics Studio" "InstallDir"
  StrCmp $0 $INSTDIR uninstallPathIsProduct
  MessageBox MB_ICONSTOP|MB_OK "The registered Network Diagnostics Studio install path does not match."
  Abort
uninstallPathIsProduct:
FunctionEnd

Section "Network Diagnostics Studio" MainSection
  SectionIn RO
  SetShellVarContext current
  SetOutPath "$INSTDIR"
  File /r "artifacts\desktop\*.*"
  WriteUninstaller "$INSTDIR\Uninstall.exe"

  CreateDirectory "$SMPROGRAMS\Network Diagnostics Studio"
  CreateShortcut "$SMPROGRAMS\Network Diagnostics Studio\Network Diagnostics Studio.lnk" "$INSTDIR\NetworkDiagnosticsStudio.exe"
  CreateShortcut "$SMPROGRAMS\Network Diagnostics Studio\Uninstall.lnk" "$INSTDIR\Uninstall.exe"
  CreateShortcut "$DESKTOP\Network Diagnostics Studio.lnk" "$INSTDIR\NetworkDiagnosticsStudio.exe"

  WriteRegStr HKCU "Software\Network Diagnostics Studio" "InstallDir" "$INSTDIR"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\NetworkDiagnosticsStudio" "DisplayName" "Network Diagnostics Studio"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\NetworkDiagnosticsStudio" "DisplayVersion" "${PRODUCT_VERSION}"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\NetworkDiagnosticsStudio" "Publisher" "Network Diagnostics Studio"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\NetworkDiagnosticsStudio" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\NetworkDiagnosticsStudio" "UninstallString" "$\"$INSTDIR\Uninstall.exe$\""
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\NetworkDiagnosticsStudio" "NoModify" 1
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\NetworkDiagnosticsStudio" "NoRepair" 1
SectionEnd

Section "Uninstall"
  SetShellVarContext current
  Delete "$SMPROGRAMS\Network Diagnostics Studio\Network Diagnostics Studio.lnk"
  Delete "$SMPROGRAMS\Network Diagnostics Studio\Uninstall.lnk"
  RMDir "$SMPROGRAMS\Network Diagnostics Studio"
  Delete "$DESKTOP\Network Diagnostics Studio.lnk"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\NetworkDiagnosticsStudio"
  DeleteRegKey HKCU "Software\Network Diagnostics Studio"
  Delete "$INSTDIR\*.*"
  RMDir /r "$INSTDIR"
SectionEnd
