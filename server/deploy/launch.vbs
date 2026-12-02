' LogServer 숨김 실행 런처. 스크립트 위치에서 설치 폴더를 계산해 숨김 모드로 실행한다.
Set fso = CreateObject("Scripting.FileSystemObject")
Set sh = CreateObject("WScript.Shell")
dir = fso.GetParentFolderName(WScript.ScriptFullName)
exe = fso.BuildPath(dir, "LogServer.exe")
sh.CurrentDirectory = dir
sh.Run """" & exe & """", 0, False
