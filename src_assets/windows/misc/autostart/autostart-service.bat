@echo off

rem Set the service to auto-start
sc config @BRAND_SERVICE_NAME@ start= auto
