@echo off
rem Abre o MultBoot em modo simulacao: leitores simulados por arquivos na pasta sim
rem leitorN.img = leitor N com cartao; leitorN.vazio = leitor N sem cartao
set __COMPAT_LAYER=RunAsInvoker
if not exist "%~dp0sim" mkdir "%~dp0sim"
if not exist "%~dp0sim\leitor1.img" powershell -NoProfile -Command "$f=[IO.File]::Create('%~dp0sim\leitor1.img'); $f.SetLength(25165824); $f.Close()"
start "" "%~dp0MultBoot.exe" --sim "%~dp0sim"
