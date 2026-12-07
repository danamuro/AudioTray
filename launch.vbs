Set WshShell = CreateObject("WScript.Shell")
Set FSO = CreateObject("Scripting.FileSystemObject")
scriptDir = FSO.GetParentFolderName(WScript.ScriptFullName)

rootExe = scriptDir & "\AudioTray.exe"
publishExe = scriptDir & "\publish\AudioTray.exe"
debugExe = scriptDir & "\bin\Debug\net10.0-windows10.0.19041.0\AudioTray.exe"
releaseExe = scriptDir & "\bin\Release\net10.0-windows10.0.19041.0\AudioTray.exe"

If FSO.FileExists(rootExe) Then
    WshShell.CurrentDirectory = scriptDir
    WshShell.Run """" & rootExe & """", 1, False
ElseIf FSO.FileExists(publishExe) Then
    WshShell.CurrentDirectory = scriptDir & "\publish"
    WshShell.Run """" & publishExe & """", 1, False
ElseIf FSO.FileExists(releaseExe) Then
    WshShell.CurrentDirectory = scriptDir & "\bin\Release\net10.0-windows10.0.19041.0"
    WshShell.Run """" & releaseExe & """", 1, False
ElseIf FSO.FileExists(debugExe) Then
    WshShell.CurrentDirectory = scriptDir & "\bin\Debug\net10.0-windows10.0.19041.0"
    WshShell.Run """" & debugExe & """", 1, False
Else
    MsgBox "No se encontró el archivo ejecutable AudioTray.exe." & vbCrLf & "Por favor ejecuta Compilar_e_Iniciar.bat primero.", vbExclamation, "AudioTray"
End If
