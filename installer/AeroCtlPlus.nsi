; AeroCtl Plus installer (NSIS 3).
;
; To build it, put these next to this script, then run "makensis AeroCtlPlus.nsi":
;   AeroCtlPlus.exe   - self-contained build: dotnet publish AeroCtl.UI -c Release -r win-x64 --self-contained true
;                       -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
;                       -p:EnableCompressionInSingleFile=true -o out-sc  (then rename out-sc\AeroCtl.UI.exe)
;   acpimof.dll       - Gigabyte's ACPI WMI provider, from Gigabyte Control Center / SmartManager
;   LICENSE.txt       - the repository's LICENSE
;   AeroCtlPlus.ico   - AeroCtl.UI\Main.ico

Unicode true
!include MUI2.nsh
!include LogicLib.nsh
!include x64.nsh
!include FileFunc.nsh
!include StrFunc.nsh
${StrStr}
${UnStrStr}

!define APPNAME "AeroCtl Plus"
!define APPVERSION "1.8.1"
!define EXENAME "AeroCtlPlus.exe"
!define TASKNAME "AeroCtl Plus"
!define OLDTASK "AeroCtl"
!define UNINSTKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\AeroCtlPlus"
!define POWERPLAN "ed9378bf-c3c9-49f0-b4b0-1035e9a519ea" ; AeroCtl's own power plan (Limits\AeroPowerPlan.cs)
!define REPOURL "https://github.com/Twicken/aeroctl-plus"
!define WMIKEY "SYSTEM\CurrentControlSet\Services\WmiAcpi"

Name "${APPNAME} ${APPVERSION}"
OutFile "AeroCtlPlus-Setup-${APPVERSION}.exe"
InstallDir "$PROGRAMFILES64\AeroCtl Plus"
InstallDirRegKey HKLM "${UNINSTKEY}" "InstallLocation"
RequestExecutionLevel admin
SetCompressor /SOLID lzma
BrandingText "${APPNAME} ${APPVERSION}"
ShowInstDetails show
ShowUninstDetails show

VIProductVersion "1.8.1.0"
VIAddVersionKey "ProductName" "${APPNAME}"
VIAddVersionKey "FileDescription" "${APPNAME} setup"
VIAddVersionKey "FileVersion" "${APPVERSION}"
VIAddVersionKey "ProductVersion" "${APPVERSION}"
VIAddVersionKey "LegalCopyright" "GPLv3 - ${REPOURL}"

!define MUI_ICON "AeroCtlPlus.ico"
!define MUI_UNICON "AeroCtlPlus.ico"
!define MUI_ABORTWARNING
!define MUI_COMPONENTSPAGE_SMALLDESC

!define MUI_WELCOMEPAGE_TITLE "${APPNAME} ${APPVERSION}"
!define MUI_WELCOMEPAGE_TEXT "AeroCtl Plus replaces Gigabyte Control Center on Gigabyte Aero laptops: fans, battery, Fn keys, keyboard lighting, plus gaming without thermal throttling.$\r$\n$\r$\nUse at your own risk. It changes your laptop's fan, power, clock and firmware settings, and has only been tested on an Aero 15 XC. Nobody involved is responsible for any damage to your device or data.$\r$\n$\r$\nThis setup installs everything needed: the app (with .NET built in) and, if it's missing, Gigabyte's WMI driver file. You don't need Control Center or Intel XTU. Don't run Control Center at the same time: both control the fans."
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "LICENSE.txt"
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_TEXT "Start ${APPNAME} now"
!define MUI_FINISHPAGE_RUN_FUNCTION startApp
!define MUI_FINISHPAGE_LINK "${APPNAME} on GitHub"
!define MUI_FINISHPAGE_LINK_LOCATION "${REPOURL}"
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"

; ---------------------------------------------------------------------------------------------------------------
; Helpers

; Is a program with this exe name running? Result in $R0 ("1" or "0").
!macro IsRunning exe un
	nsExec::ExecToStack '"$SYSDIR\tasklist.exe" /FI "IMAGENAME eq ${exe}" /NH'
	Pop $R1
	Pop $R2
	${${un}StrStr} $R3 $R2 "${exe}"
	StrCpy $R0 "0"
	${If} $R3 != ""
		StrCpy $R0 "1"
	${EndIf}
!macroend

; Ask the user to close AeroCtl (any version) before carrying on: it would fight over the fans and power plan.
!macro WaitForAeroCtl un
	${Do}
		StrCpy $R9 "0"
		!insertmacro IsRunning "${EXENAME}" "${un}"
		${If} $R0 == "1"
			StrCpy $R9 "1"
		${EndIf}
		!insertmacro IsRunning "AeroCtl.exe" "${un}"
		${If} $R0 == "1"
			StrCpy $R9 "1"
		${EndIf}
		!insertmacro IsRunning "AeroCtl.UI.exe" "${un}"
		${If} $R0 == "1"
			StrCpy $R9 "1"
		${EndIf}
		${If} $R9 == "0"
			${ExitDo}
		${EndIf}
		MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "AeroCtl is running.$\r$\n$\r$\nRight-click its tray icon and choose Exit AeroCtl (that puts your fans and power settings back), then click Retry." IDRETRY +2
		Abort
	${Loop}
!macroend

Function .onInit
	${IfNot} ${RunningX64}
		MessageBox MB_ICONSTOP "${APPNAME} needs 64-bit Windows 10 or 11."
		Abort
	${EndIf}
	SetRegView 64

	; Made for Gigabyte laptops: the WMI driver file is Gigabyte's.
	ReadRegStr $0 HKLM "HARDWARE\DESCRIPTION\System\BIOS" "SystemManufacturer"
	${StrStr} $1 $0 "GIGABYTE"
	${If} $1 == ""
		${StrStr} $1 $0 "Gigabyte"
	${EndIf}
	${If} $1 == ""
		MessageBox MB_YESNO|MB_ICONEXCLAMATION "This doesn't look like a Gigabyte laptop (manufacturer: $0).$\r$\n$\r$\n${APPNAME} is made for Gigabyte Aero and Aorus laptops. Install anyway?" IDYES +2
		Abort
	${EndIf}
FunctionEnd

Function startApp
	; Through the autostart task if it was created (starts it the same way as at sign-in), otherwise directly.
	nsExec::ExecToStack '"$SYSDIR\schtasks.exe" /Run /TN "${TASKNAME}"'
	Pop $0
	${If} $0 != "0"
		Exec '"$INSTDIR\${EXENAME}"'
	${EndIf}
FunctionEnd

; ---------------------------------------------------------------------------------------------------------------
; Sections

Section "${APPNAME}" SecApp
	SectionIn RO
	!insertmacro WaitForAeroCtl ""
	SetShellVarContext all

	SetOutPath "$INSTDIR"
	File "${EXENAME}"
	File "AeroCtlPlus.ico"
	File "LICENSE.txt"
	WriteUninstaller "$INSTDIR\Uninstall.exe"

	CreateShortcut "$SMPROGRAMS\${APPNAME}.lnk" "$INSTDIR\${EXENAME}" "" "$INSTDIR\${EXENAME}" 0

	WriteRegStr HKLM "${UNINSTKEY}" "DisplayName" "${APPNAME}"
	WriteRegStr HKLM "${UNINSTKEY}" "DisplayVersion" "${APPVERSION}"
	WriteRegStr HKLM "${UNINSTKEY}" "Publisher" "AeroCtl Plus"
	WriteRegStr HKLM "${UNINSTKEY}" "URLInfoAbout" "${REPOURL}"
	WriteRegStr HKLM "${UNINSTKEY}" "DisplayIcon" "$INSTDIR\${EXENAME}"
	WriteRegStr HKLM "${UNINSTKEY}" "InstallLocation" "$INSTDIR"
	WriteRegStr HKLM "${UNINSTKEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
	WriteRegDWORD HKLM "${UNINSTKEY}" "NoModify" 1
	WriteRegDWORD HKLM "${UNINSTKEY}" "NoRepair" 1
	${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
	IntFmt $0 "0x%08X" $0
	WriteRegDWORD HKLM "${UNINSTKEY}" "EstimatedSize" "$0"
SectionEnd

Section "Gigabyte WMI driver file (if missing)" SecWmi
	; Fans, battery, keyboard and the thermal target all go through Gigabyte's ACPI WMI interface, which Windows only
	; knows about once this file is registered. Left alone if it's already set up (e.g. by Control Center).
	ReadRegStr $0 HKLM "${WMIKEY}" "MofImagePath"
	ExpandEnvStrings $1 $0
	${DisableX64FSRedirection}
	${If} $0 != ""
	${AndIf} ${FileExists} "$1"
		${EnableX64FSRedirection}
		DetailPrint "Gigabyte's WMI driver file is already set up ($1)."
	${Else}
		SetOutPath "$WINDIR\System32"
		File "acpimof.dll"
		SetOutPath "$WINDIR\SysWOW64"
		File "acpimof.dll"
		${EnableX64FSRedirection}
		WriteRegStr HKLM "${WMIKEY}" "MofImagePath" "$WINDIR\System32\acpimof.dll"
		DetailPrint "Installed Gigabyte's WMI driver file. Windows needs a restart before ${APPNAME} can use it."
		SetRebootFlag true
	${EndIf}
	SetOutPath "$INSTDIR"
SectionEnd

Section "Start with Windows" SecAutostart
	; A scheduled task starts it at sign-in with administrator rights, without a prompt each time.
	InitPluginsDir
	FileOpen $0 "$PLUGINSDIR\task.xml" w
	FileWriteUTF16LE /BOM $0 '<?xml version="1.0" encoding="UTF-16"?>$\r$\n'
	FileWriteUTF16LE $0 '<Task version="1.3" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">$\r$\n'
	FileWriteUTF16LE $0 '  <RegistrationInfo><Description>Starts ${APPNAME} when you sign in.</Description></RegistrationInfo>$\r$\n'
	FileWriteUTF16LE $0 '  <Triggers><LogonTrigger><Enabled>true</Enabled><Delay>PT5S</Delay></LogonTrigger></Triggers>$\r$\n'
	FileWriteUTF16LE $0 '  <Principals><Principal id="Author"><GroupId>S-1-5-32-545</GroupId><RunLevel>HighestAvailable</RunLevel></Principal></Principals>$\r$\n'
	FileWriteUTF16LE $0 '  <Settings>$\r$\n'
	FileWriteUTF16LE $0 '    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>$\r$\n'
	FileWriteUTF16LE $0 '    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>$\r$\n'
	FileWriteUTF16LE $0 '    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>$\r$\n'
	FileWriteUTF16LE $0 '    <AllowHardTerminate>false</AllowHardTerminate>$\r$\n'
	FileWriteUTF16LE $0 '    <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>$\r$\n'
	FileWriteUTF16LE $0 '    <AllowStartOnDemand>true</AllowStartOnDemand>$\r$\n'
	FileWriteUTF16LE $0 '    <Enabled>true</Enabled>$\r$\n'
	FileWriteUTF16LE $0 '    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>$\r$\n'
	FileWriteUTF16LE $0 '    <Priority>5</Priority>$\r$\n'
	FileWriteUTF16LE $0 '  </Settings>$\r$\n'
	FileWriteUTF16LE $0 '  <Actions Context="Author"><Exec><Command>"$INSTDIR\${EXENAME}"</Command><WorkingDirectory>$INSTDIR</WorkingDirectory></Exec></Actions>$\r$\n'
	FileWriteUTF16LE $0 '</Task>$\r$\n'
	FileClose $0
	nsExec::ExecToLog '"$SYSDIR\schtasks.exe" /Create /TN "${TASKNAME}" /XML "$PLUGINSDIR\task.xml" /F'
	Pop $0
	${If} $0 == "0"
		DetailPrint "${APPNAME} will start when you sign in."
	${Else}
		DetailPrint "Couldn't set up starting with Windows (schtasks error $0)."
	${EndIf}

	; An older AeroCtl (e.g. installed with AeroMinimal) starting at sign-in too would fight over the fans.
	nsExec::ExecToStack '"$SYSDIR\schtasks.exe" /Query /TN "${OLDTASK}"'
	Pop $0
	Pop $1
	${If} $0 == "0"
		nsExec::ExecToLog '"$SYSDIR\schtasks.exe" /Change /TN "${OLDTASK}" /DISABLE'
		WriteRegDWORD HKLM "${UNINSTKEY}" "DisabledOldTask" 1
		DetailPrint "Turned off the older AeroCtl's autostart (task $\"${OLDTASK}$\"); uninstalling ${APPNAME} turns it back on."
	${EndIf}
SectionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
	!insertmacro MUI_DESCRIPTION_TEXT ${SecApp} "The app itself. .NET is built in, so nothing else needs installing."
	!insertmacro MUI_DESCRIPTION_TEXT ${SecWmi} "Gigabyte's ACPI WMI driver file, which AeroCtl Plus needs to talk to the laptop. Only installed if it isn't set up already; needs a restart."
	!insertmacro MUI_DESCRIPTION_TEXT ${SecAutostart} "Start AeroCtl Plus when you sign in, with administrator rights and no prompt. Turns off an older AeroCtl autostart if there is one."
!insertmacro MUI_FUNCTION_DESCRIPTION_END

; ---------------------------------------------------------------------------------------------------------------
; Uninstaller

Function un.onInit
	SetRegView 64
FunctionEnd

Section "Uninstall"
	!insertmacro WaitForAeroCtl "Un"
	SetShellVarContext all

	nsExec::ExecToLog '"$SYSDIR\schtasks.exe" /Delete /TN "${TASKNAME}" /F'

	; AeroCtl's own power plan (AeroCtl puts the previous plan back when it closes; Balanced if it's still in use).
	nsExec::ExecToStack '"$SYSDIR\cmd.exe" /c $SYSDIR\powercfg.exe /getactivescheme | $SYSDIR\find.exe /i ${POWERPLAN}'
	Pop $0
	Pop $1
	${If} $0 == 0
		nsExec::ExecToLog '"$SYSDIR\powercfg.exe" /setactive 381b4222-f694-41f0-9685-ff5bb260df2e'
	${EndIf}
	nsExec::ExecToLog '"$SYSDIR\powercfg.exe" /delete ${POWERPLAN}'

	ReadRegDWORD $0 HKLM "${UNINSTKEY}" "DisabledOldTask"
	${If} $0 == 1
		nsExec::ExecToLog '"$SYSDIR\schtasks.exe" /Change /TN "${OLDTASK}" /ENABLE'
	${EndIf}

	Delete "$SMPROGRAMS\${APPNAME}.lnk"
	Delete "$INSTDIR\${EXENAME}"
	Delete "$INSTDIR\AeroCtlPlus.ico"
	Delete "$INSTDIR\LICENSE.txt"
	Delete "$INSTDIR\Uninstall.exe"
	RMDir "$INSTDIR"
	DeleteRegKey HKLM "${UNINSTKEY}"

	; Gigabyte's WMI driver file stays (other Gigabyte software uses it too), and so do your settings and logs.
	DetailPrint "Your settings and logs are kept in %LOCALAPPDATA%\AeroCtl. Gigabyte's WMI driver file is left in place."
SectionEnd
