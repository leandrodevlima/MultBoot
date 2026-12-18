@echo off
rem Lista os discos e leitores vistos pelo programa (somente leitura) e salva em diagnostico.txt
start "" "%~dp0MultBoot.exe" --diagnostico "%~dp0diagnostico.txt"
