#!/usr/bin/env bash
# Read-only check for macOS (including Bash 3.2) and Linux.
set -eo pipefail
export LC_ALL=C
fail() { printf 'Unverified: %s\n' "$*" >&2; exit 2; }

case $(uname -s) in
    Darwin) platform=mac ;;
    Linux)  platform=linux ;;
    *) fail "Use check_dll_approval.ps1 on Windows" ;;
esac
command -v xmllint >/dev/null || fail "xmllint is required"
cd -L -- "${1:-${BAROTRAUMA_GAME_DIR:?Pass the game directory}}" || exit 2
game=$PWD

# Keep paths as XML values, never interpolate them into XPath expressions.
key="translate(local-name(),'ABCDEFGHIJKLMNOPQRSTUVWXYZ','abcdefghijklmnopqrstuvwxyz')"
xml() { xmllint --nonet --xpath "$2" "$1" || fail "Cannot read $1"; }
attribute() { xml "$1" "string(($2)[$3]/@*[$key='$4'])"; }
expand_path() {
    local value=${1//\\//}
    [[ -n $value ]] || fail "Missing path in $2"
    case $value in
        %[Mm][Oo][Dd][Dd][Ii][Rr]%/*) value="$mod/${value:9}" ;;
        /*) ;;
        *) value="$game/$value" ;;
    esac
    if [[ -d ${value%/*} ]]; then
        (cd -L -- "${value%/*}" && printf '%s/%s' "$PWD" "${value##*/}")
    else
        printf '%s' "$value"
    fi
}

native="$game/Data/approvedassemblies.xml"
paths=() hashes=() checked=()
if [[ -e $native ]]; then
    rows="/*/*[$key='approvedassembly']"
    count=$(xml "$native" "count($rows)")
    for ((i=1; i<=count; i++)); do
        file=$(attribute "$native" "$rows" "$i" filepath)
        hash=$(attribute "$native" "$rows" "$i" hash | tr A-F a-f)
        [[ -n $file && $hash =~ ^[a-f0-9]{7,32}$ ]] || fail "Invalid approval in $native"
        paths+=("$file")
        hashes+=("$hash")
    done
fi

matched=0 client=0 server=0
check_dll() {
    local dll=$1 prior digest saved='' moved=0 status=Missing j
    for prior in "${checked[@]}"; do [[ $dll != "$prior" ]] || return 0; done
    checked+=("$dll")
    case ${dll##*/} in
        BarotraumaMCPClient.dll) client=1 ;;
        BarotraumaMCPServer.dll) server=1 ;;
    esac
    if [[ -f $dll ]]; then
        if [[ $platform == mac ]]; then
            digest=$(md5 -q "$dll")
        else
            digest=$(md5sum < "$dll")
            digest=${digest%% *}
        fi
        for j in "${!paths[@]}"; do
            if [[ $dll == "${paths[j]}" ]]; then saved=${hashes[j]}; fi
            if [[ $digest == "${hashes[j]}"* ]]; then moved=1; fi
        done
        if [[ -n $saved && $digest == "$saved"* ]]; then
            matched=$((matched + 1))
            return 0
        elif [[ -n $saved ]]; then status=Modified
        elif ((moved)); then status=Moved
        else status=New
        fi
    fi
    printf '%s  %s\n' "$status" "$dll"
}

config="$game/config_player.xml"
packages="/*/*[$key='contentpackages']/*[$key='corepackage'] | /*/*[$key='contentpackages']/*[$key='regularpackages']/*[$key='package']"
plugins="/*/*[$key='plugininfo']"
assemblies="/*/*[$key='mainassemblyinfo' or $key='extraassemblyinfo']"
n=$(xml "$config" "count($packages)")
for ((i=1; i<=n; i++)); do
    raw=$(attribute "$config" "$packages" "$i" path)
    list=$(expand_path "$raw" "$config")
    mod=${list%/*}
    m=$(xml "$list" "count($plugins)")
    for ((j=1; j<=m; j++)); do
        [[ ! -e $mod/assemblies.sig ]] || fail "Native signature verification required: $list"
        raw=$(attribute "$list" "$plugins" "$j" file)
        info=$(expand_path "$raw" "$list")
        kmax=$(xml "$info" "count($assemblies)")
        for ((k=1; k<=kmax; k++)); do
            targets=$(attribute "$info" "$assemblies" "$k" platforms | tr A-Z a-z | tr -d '[:space:]')
            [[ -z $targets || $targets =~ ^(any|mac|linux|windows)(,(any|mac|linux|windows))*$ ]] || fail "Unknown platform in $info"
            case ",${targets:-any}," in *",any,"*|*",$platform,"*) ;; *) continue ;; esac
            raw=$(attribute "$info" "$assemblies" "$k" assemblypath)
            dll=$(expand_path "$raw" "$info")
            check_dll "$dll"
        done
    done
done
printf 'Native client approvals: %s/%s matched\n' "$matched" "${#checked[@]}"
((client && server)) || fail "Check that BarotraumaMCP is enabled and declares both platform DLLs"
((matched == ${#checked[@]}))
