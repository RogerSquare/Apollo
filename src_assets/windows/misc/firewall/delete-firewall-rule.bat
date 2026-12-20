@echo off

set RULE_NAME="@BRAND_FIREWALL_RULE@"

rem Delete the rule
netsh advfirewall firewall delete rule name=%RULE_NAME%
