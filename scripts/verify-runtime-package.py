"""Inspect a complete self-contained published folder without executing foreign binaries."""
import argparse
import json
from pathlib import Path

parser=argparse.ArgumentParser(description=__doc__)
parser.add_argument('directory',type=Path)
parser.add_argument('--rid',choices=['win-x64','osx-arm64','osx-x64','linux-x64','linux-arm64'],required=True)
parser.add_argument('--runtime',default='10.0.15')
parser.add_argument('--output',type=Path,required=True)
args=parser.parse_args();root=args.directory
data=json.loads((root/'CodexSwitch.runtimeconfig.json').read_text(encoding='utf-8'))['runtimeOptions']
frameworks={value['name']:value['version'] for value in data.get('includedFrameworks',[])}
expected={'Microsoft.NETCore.App':args.runtime}
if args.rid.startswith('win'):expected['Microsoft.WindowsDesktop.App']=args.runtime
if data['tfm']!='net10.0' or frameworks!=expected:raise SystemExit('Package does not contain the reviewed self-contained runtime')
names=['CodexSwitch.dll','ZstdSharp.dll','CodexSwitch.deps.json','System.Private.CoreLib.dll']+(['CodexSwitch.exe','coreclr.dll','hostfxr.dll'] if args.rid.startswith('win') else
    ['CodexSwitch','libcoreclr.so','libhostfxr.so'] if args.rid.startswith('linux') else ['CodexSwitch','libcoreclr.dylib','libhostfxr.dylib'])
if any(not(root/name).is_file() for name in names):raise SystemExit('Incomplete self-contained package')
if args.rid.startswith('win'):
    if not (root/'licenses/ZstdSharp.LICENSE.txt').is_file():raise SystemExit('Missing ZstdSharp license')
    backend=root/'backend'
    backend_names=['ZstdSharp.dll','licenses/ZstdSharp.LICENSE.txt','CodexSwitch.Backend.exe','CodexSwitch.Backend.dll','CodexSwitch.Backend.deps.json','CodexSwitch.Backend.runtimeconfig.json','System.Private.CoreLib.dll','coreclr.dll','hostfxr.dll']
    if any(not (backend/name).is_file() for name in backend_names):raise SystemExit('The Windows desktop backend package is incomplete')
    if (backend/'CodexSwitch.Backend.json').exists():raise SystemExit('An owner backend configuration must never be packaged')
    backend_runtime=json.loads((backend/'CodexSwitch.Backend.runtimeconfig.json').read_text(encoding='utf-8'))['runtimeOptions']
    if backend_runtime['tfm']!='net10.0' or {item['name']:item['version'] for item in backend_runtime.get('includedFrameworks',[])}!={'Microsoft.NETCore.App':args.runtime}:
        raise SystemExit('Desktop backend does not contain the reviewed self-contained runtime')
    backend_deps=json.loads((backend/'CodexSwitch.Backend.deps.json').read_text(encoding='utf-8'))
    if not backend_deps['runtimeTarget']['name'].endswith('/win-x64'):raise SystemExit('Desktop backend runtime identifier differs')
    backend_target=backend_deps['targets'][backend_deps['runtimeTarget']['name']]
    backend_assets={asset for key,item in backend_deps['libraries'].items() if item['type']=='project' for asset in backend_target[key].get('runtime',{})}
    if not {'CodexSwitch.Backend.dll','CodexSwitch.Application.dll','CodexSwitch.Core.dll','CodexSwitch.Protocol.dll'}.issubset(backend_assets) or any(not (backend/asset).is_file() for asset in backend_assets):
        raise SystemExit('Desktop backend project dependencies are incomplete')
    relay = root / 'diagnostics'
    relay_names = ['CodexSwitch.Diagnostics.exe', 'CodexSwitch.Diagnostics.dll', 'CodexSwitch.Diagnostics.deps.json',
                   'CodexSwitch.Diagnostics.runtimeconfig.json', 'System.Private.CoreLib.dll', 'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll']
    if any(not (relay / name).is_file() for name in relay_names):
        raise SystemExit('The optional Windows Diagnostic Relay package is incomplete')
    if any(path.is_file() and (path.name.lower() in ('codexswitch.diagnostics.json', 'installation.json')
                              or path.name.lower().startswith('events-')) for path in relay.rglob('*')):
        raise SystemExit('Private Diagnostic Relay state or captures must never be packaged')
    relay_runtime = json.loads((relay / 'CodexSwitch.Diagnostics.runtimeconfig.json').read_text(encoding='utf-8'))['runtimeOptions']
    relay_frameworks = {item['name']: item['version'] for item in relay_runtime.get('includedFrameworks', [])}
    if relay_runtime['tfm'] != 'net10.0' or relay_frameworks != {'Microsoft.NETCore.App': args.runtime, 'Microsoft.AspNetCore.App': args.runtime}:
        raise SystemExit('Diagnostic Relay does not contain the reviewed self-contained runtime')
    relay_deps = json.loads((relay / 'CodexSwitch.Diagnostics.deps.json').read_text(encoding='utf-8'))
    if not relay_deps['runtimeTarget']['name'].endswith('/win-x64'):
        raise SystemExit('Diagnostic Relay runtime identifier differs')
    for name in ['CodexSwitch.Sensors.exe','PawnIO-Modules.LGPL-2.1.txt','SOURCE.md','module-source/AMDFamily17.p','module-source/IntelMSR.p','module-source/pawnio.inc']:
        if not (root/'sensors'/name).is_file():raise SystemExit('Native CPU sensor worker or corresponding source/license missing')
    worker=(root/'sensors/CodexSwitch.Sensors.exe').read_bytes()
    pe=int.from_bytes(worker[60:64],'little'); optional=pe+24; cli=optional+112+14*8
    if worker[pe:pe+4]!=b'PE\0\0' or int.from_bytes(worker[pe+4:pe+6],'little')!=0x8664 or int.from_bytes(worker[optional:optional+2],'little')!=0x20b:
        raise SystemExit('CPU worker is not a native Windows x64 image')
    if int.from_bytes(worker[optional+68:optional+70],'little')!=2 or worker[cli:cli+8]!=bytes(8):
        raise SystemExit('CPU worker must be a windowless NativeAOT GUI-subsystem executable without a CLR startup directory')
if args.rid.startswith('linux'):
    native=root/'libcodex-switch-secret-1.so.0'
    if not native.is_file() or not (root/'licenses/libsecret.LGPL-2.1.txt').is_file():raise SystemExit('Linux encrypted Secret Service library/license is missing')
    header=native.read_bytes()[:20]
    machine=62 if args.rid=='linux-x64' else 183
    if len(header)!=20 or header[:6]!=b'\x7fELF\x02\x01' or int.from_bytes(header[18:20],'little')!=machine:raise SystemExit('Linux native Secret Service library architecture is invalid')
deps=json.loads((root/'CodexSwitch.deps.json').read_text(encoding='utf-8'))
if not deps['runtimeTarget']['name'].endswith('/'+args.rid):raise SystemExit('Runtime identifier mismatch')
target=deps['targets'][deps['runtimeTarget']['name']]
project_assets=sorted(asset for key,value in deps['libraries'].items() if value['type']=='project' for asset in target[key].get('runtime',{}))
required={'CodexSwitch.Core.dll','CodexSwitch.PlatformSecurity.dll','CodexSwitch.DesktopClient.dll','CodexSwitch.Protocol.dll','CodexSwitch.Sqlite.dll','CodexSwitch.Hardware.dll','CodexSwitch.Application.dll'}
if not args.rid.startswith('win'):required.add('CodexSwitch.Desktop.dll')
if not required.issubset(project_assets) or any(not(root/asset).is_file() for asset in project_assets):
    raise SystemExit('Published project dependencies are incomplete')
value={'schema':1,'rid':args.rid,'tfm':data['tfm'],'frameworks':frameworks,'files':sum(path.is_file() for path in root.rglob('*')),
    'projectRuntimeAssets':project_assets,
    'scope':'Full published-folder runtime/target inspection; foreign binaries not executed, no install/account/switch acceptance.'}
args.output.parent.mkdir(parents=True,exist_ok=True);args.output.write_text(json.dumps(value,indent=2)+'\n',encoding='utf-8');print(json.dumps(value))
