@echo off
rem Fixed-path installer build: obfuscated+signed output lives in obf-out\.
rem /S value must be quoted as a whole for ISCC; cmd passes it verbatim.
"C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /Ssigncmd="%~dp0sign-tool.cmd $f" "%~dp0setup.iss"
exit /b %errorlevel%
