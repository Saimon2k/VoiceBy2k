#!/usr/bin/env bash
# Обёртка над локальным .NET SDK, установленным внутри рабочей папки.
# Держит все кэши NuGet/CLI внутри репозитория, чтобы не зависеть от ~/.nuget.
#
# Почему так: среда сборки (sandbox) даёт read-only /run/user/1000 и пустой /dev/shm,
# из-за чего первый запуск CLI падает на создании named mutex для миграций NuGet.
# Обход: отключаем XDG_RUNTIME_DIR, уводим TMPDIR/XDG_DATA_HOME в рабочую папку,
# создаём sentinel первого запуска и маркер выполненных NuGet-миграций — тогда
# CLI не создаёт именованные mutex-объекты, недоступные в sandbox.
set -euo pipefail

# Корень репозитория определяется по расположению самого скрипта (портативно для GitHub).
ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"

export DOTNET_ROOT="$ROOT/.dotnet"
export PATH="$DOTNET_ROOT:$PATH"
export DOTNET_CLI_HOME="$ROOT/.dotnet-home"
export NUGET_PACKAGES="$ROOT/.nuget-packages"
export TMPDIR="$ROOT/.tmp"
export XDG_DATA_HOME="$ROOT/.xdg-data"
mkdir -p "$TMPDIR" "$DOTNET_CLI_HOME/.dotnet" "$XDG_DATA_HOME/NuGet/Migrations"

# Маркер «миграции NuGet уже выполнены»: без него NuGet создаёт named mutex "NuGet-Migrations".
touch "$XDG_DATA_HOME/NuGet/Migrations/1"

unset XDG_RUNTIME_DIR

for sdk_dir in "$DOTNET_ROOT"/sdk/*/; do
  [ -d "$sdk_dir" ] || continue
  touch "$DOTNET_CLI_HOME/.dotnet/$(basename "$sdk_dir").dotnetFirstUseSentinel"
done

# Android toolchain, если локальные SDK уже скачаны (см. README, Шаг 2).
export ANDROID_HOME="$ROOT/android-sdk"
export ANDROID_SDK_ROOT="$ANDROID_HOME"
if [ -d "$ROOT/jdk" ]; then
  export JAVA_HOME="$ROOT/jdk"
  export PATH="$JAVA_HOME/bin:$PATH"
fi

export DOTNET_NOLOGO=1
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_GENERATE_ASPNET_CERTIFICATE=false
export DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false

exec dotnet "$@"
