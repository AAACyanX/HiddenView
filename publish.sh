#!/usr/bin/env bash
set -e
cd "$(dirname "$0")"
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
echo "发布完成：bin/Release/net10.0-windows/win-x64/publish/HiddenView.exe"
