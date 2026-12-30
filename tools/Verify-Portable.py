"""Non-destructive package checks. Does not open the main editor or user projects.
Usage: python Verify-Portable.py PORTABLE_DIRECTORY [--gpu] [--ai] [--runtime VERSION]
"""
import argparse,concurrent.futures,hashlib,json,os,pathlib,subprocess,tempfile

def main():
    p=argparse.ArgumentParser()
    p.add_argument('directory',type=pathlib.Path)
    p.add_argument('--gpu',action='store_true')
    p.add_argument('--ai',action='store_true')
    p.add_argument('--runtime', help='Expected Microsoft.NETCore.App version in each component')
    p.add_argument('--manifest', action='store_true', help='Verify all listed archive files before startup')
    args=p.parse_args()
    root=args.directory.resolve();env=dict(os.environ)
    env['DOTNET_ROOT']=str(root/'not-installed');env['DOTNET_MULTILEVEL_LOOKUP']='0'
    for path in ('Prometheus.Client.exe','hostfxr.dll','hostpolicy.dll','coreclr.dll','Runtime/ffmpeg/ffmpeg.exe','Runtime/ffmpeg/ffprobe.exe','yt-dlp.exe',
                 'Runtime/node/node.exe','Runtime/node/LICENSE','licenses/node/24.22.1/SHASUMS256.txt',
                 'Launch-Portable.ps1','Abrir Prometheus 4.cmd','McpBridge/Prometheus.McpBridge.exe','MgtLive/Prometheus.MgtLive.exe','MgtLive/libcef.dll','LICENSE','licenses/TERCEROS.md'):
        if not (root/path).is_file():raise RuntimeError('Missing '+path)
    def sha(path):
        with path.open('rb') as file:
            return hashlib.file_digest(file, 'sha256').hexdigest()
    if args.manifest:
        manifest = json.loads((root/'FILES-SHA256.json').read_text(encoding='utf-8'))
        assert root.name == 'Prometheus-' + manifest['version'], manifest['version']
        def check(entry):
            relative = pathlib.PurePosixPath(entry['path'])
            assert not relative.is_absolute() and '..' not in relative.parts and ':' not in str(relative), relative
            file = root/relative
            assert file.stat().st_size == entry['bytes'] and sha(file) == entry['sha256'], relative
        with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
            for index, _ in enumerate(pool.map(check, manifest['files']), 1):
                if index % 5000 == 0:
                    print(f'Verified {index}/{len(manifest["files"])} extracted files', flush=True)
        print(f"PASS SHA-256 of {len(manifest['files'])} extracted files", flush=True)
    checksums = dict((filename, checksum) for checksum, filename in
                     (line.split(maxsplit=1) for line in (root/'licenses/node/24.22.1/SHASUMS256.txt').read_text().splitlines() if line.strip()))
    assert sha(root/'Runtime/node/node.exe') == checksums['win-x64/node.exe']
    assert sha(root/'Runtime/node/LICENSE') == sha(root/'licenses/node/24.22.1/LICENSE')
    node_env = {k: v for k, v in env.items() if k.upper() not in ('NODE_OPTIONS', 'NODE_PATH')}
    node = subprocess.run([str(root/'Runtime/node/node.exe'), '--version'], env=node_env, cwd=root.parent,
                          text=True, capture_output=True, timeout=20, check=True)
    assert node.stdout.strip() == 'v24.22.1', node
    print('PASS Node.js v24.22.1 checksum, notices and startup')
    with tempfile.TemporaryDirectory(prefix='cwd ajeno ', dir=root.parent) as folder:
        foreign = pathlib.Path(folder)
        poison = foreign/'perfil-no-permitido'
        route_vars = ('PROMETHEUS_PROFILE_ROOT','PROMETHEUS_RUNTIME_ROOT','PROMETHEUS_SAM2_ROOT',
                      'PROMETHEUS_SAM2_PYTHON','PROMETHEUS_WHISPER_ROOT','PROMETHEUS_WHISPER_PYTHON',
                      'PROMETHEUS_SAM2_SCRIPT','PROMETHEUS_SAM2_TRACK_SCRIPT','PROMETHEUS_WHISPER_SCRIPT',
                      'PROMETHEUS_FFMPEG','PROMETHEUS_FFPROBE','PROMETHEUS_WEB_SETTINGS',
                      'PROMETHEUS_RECOVERY_ROOT','PROMETHEUS_MCP_PIPE_NAME','TEMP','TMP')
        probe_env = {**env, **dict.fromkeys(route_vars, str(poison))}
        direct = subprocess.run([str(root/'Prometheus.Client.exe'), '--portable-diagnostics'], cwd=foreign,
                                env=probe_env, text=True, capture_output=True, timeout=30, check=True)
        cmd = str(pathlib.Path(os.environ['SystemRoot'])/'System32/cmd.exe')
        # cmd needs an extra pair of quotes around a command starting with a quoted executable.
        command = f'{cmd} /d /s /c ""{root / "Abrir Prometheus 4.cmd"}" --portable-diagnostics"'
        launcher = subprocess.run(command, cwd=foreign, env=probe_env, text=True, capture_output=True,
                                  timeout=60, check=True)
        actual = json.loads(direct.stdout)
        assert actual == json.loads(launcher.stdout), (direct.stdout, launcher.stdout)
        assert pathlib.Path(actual['portable']) == root
        assert pathlib.Path(actual['profile']) == root/'Perfil'
        assert pathlib.Path(actual['temp']) == root/'Perfil/Temp'
        assert pathlib.Path(actual['recovery']) == root/'Perfil/Recuperacion'
        assert pathlib.Path(actual['webSettings']) == root/'Perfil/web.json'
        assert pathlib.Path(actual['runtime']['runtime_root']) == root/'Runtime'
        for engine in ('sam','sam_tracking','whisper'):
            for key in ('python','script','model'):
                assert pathlib.Path(actual['runtime'][engine][key]).is_relative_to(root/'Runtime'), (engine,key)
        assert pathlib.Path(actual['runtime']['ffmpeg']) == root/'Runtime/ffmpeg/ffmpeg.exe'
        assert pathlib.Path(actual['runtime']['ffprobe']) == root/'Runtime/ffmpeg/ffprobe.exe'
        assert str(poison) not in direct.stdout and not poison.exists()
    print('PASS direct launch and CMD launcher with alternate cwd, spaces and inherited external paths')
    runtimes = {}
    for folder, assembly in (('', 'Prometheus.Client'), ('McpBridge', 'Prometheus.McpBridge'), ('MgtLive', 'Prometheus.MgtLive')):
        component = root / folder
        config = json.loads((component / (assembly + '.runtimeconfig.json')).read_text(encoding='utf-8'))
        version = next((item['version'] for item in config['runtimeOptions'].get('includedFrameworks', [])
                        if item['name'] == 'Microsoft.NETCore.App'), None)
        assert version and (component / 'coreclr.dll').is_file(), f'{assembly} is missing its self-contained runtime'
        runtimes[assembly] = version
    assert len(set(runtimes.values())) == 1, runtimes
    assert args.runtime is None or all(version == args.runtime for version in runtimes.values()), runtimes
    print('PASS bundled .NET runtimes: ' + ', '.join(f'{name} {version}' for name, version in runtimes.items()))
    requests=[{'jsonrpc':'2.0','id':1,'method':'initialize','params':{'protocolVersion':'2025-11-25','capabilities':{},'clientInfo':{'name':'portable-verifier','version':'1'}}},
              {'jsonrpc':'2.0','id':2,'method':'tools/list'}]
    result=subprocess.run([str(root/'McpBridge/Prometheus.McpBridge.exe')],input='\n'.join(json.dumps(x) for x in requests)+'\n',text=True,capture_output=True,timeout=20,env=env,cwd=root)
    if result.returncode:raise RuntimeError(result.stderr)
    replies=[json.loads(line) for line in result.stdout.splitlines()]
    dependencies=json.loads((root/'Prometheus.Client.deps.json').read_text(encoding='utf-8'))
    expected_version=next(key.split('/',1)[1] for key in dependencies['libraries'] if key.startswith('Prometheus.Client/'))
    assert replies[0]['result']['serverInfo']['version']==expected_version,replies
    names = {tool['name'] for tool in replies[1]['result']['tools']}
    assert {'get_state', 'export_sequence', 'mgt_guide', 'premiere_interchange'} <= names, replies
    print(f'PASS self-contained MCP initialization; {len(names)} tools')
    for tool in ('ffmpeg','ffprobe'):
        result=subprocess.run([str(root/('Runtime/ffmpeg/'+tool+'.exe')),'-version'],capture_output=True,text=True,timeout=20,env=env,cwd=root)
        assert result.returncode==0,result.stderr
        assert tool+' version 9.1-prometheus-3.19.9' in result.stdout,result.stdout
    print('PASS multimedia tool startup')
    for origin in (root / 'Runtime').rglob('*.dist-info/direct_url.json'):
        record = json.loads(origin.read_text(encoding='utf-8'))
        assert not record.get('url', '').lower().startswith('file:'), origin.relative_to(root)
    print('PASS Python package metadata contains no local wheel origins')
    if args.gpu:
        result=subprocess.run([str(root/'MgtLive/Prometheus.MgtLive.exe'),'--gpu-probe'],capture_output=True,text=True,timeout=60,env=env,cwd=root)
        assert result.returncode==0,(result.stdout,result.stderr)
        assert 'gpu-ok' in result.stdout,result.stdout
        with tempfile.TemporaryDirectory(prefix='prometheus-mgt-qa-') as temp:
            sample = root / 'Ejemplos MGT/composition.mgt.json'
            if not sample.is_file():
                sample = pathlib.Path(temp) / 'composition.mgt.json'
                sample.write_text(json.dumps({
                    'version': 4, 'name': 'Portable QA',
                    'parameters': [
                        {'id': 'color', 'label': 'Color', 'type': 'color', 'default': '#ff0000'},
                        {'id': 'title', 'label': 'Title', 'type': 'text', 'default': 'QA'}
                    ],
                    'html': '<div id="box"><span id="title"></span></div>',
                    'css': '#box{position:absolute;left:10%;top:20%;width:80%;height:60%;background:red;text-align:center} #title{position:absolute;left:45%;top:45%;font-size:30px}',
                    'render': "ctx.root.querySelector('#box').style.backgroundColor=ctx.params.color; ctx.root.querySelector('#title').textContent=ctx.params.title;",
                    'recommended': {'duration': 6, 'aspect': 'horizontal'}
                }), encoding='utf-8')
            result=subprocess.run([str(root/'MgtLive/Prometheus.MgtLive.exe'),'--client-probe',str(sample)],capture_output=True,text=True,timeout=120,env=env,cwd=root)
        assert result.returncode==0,(result.stdout,result.stderr)
        assert 'cross-process-gpu-ok' in result.stdout,result.stdout
        print('PASS CEF GPU texture, alpha, live parameters and cross-process sharing')
    if args.ai:
        runtime = root / 'Runtime'
        python = runtime / 'whisper/python/python.exe'
        sam = runtime / 'sam2'
        whisper_script = (
            'import faster_whisper, ctranslate2, sys; '
            'faster_whisper.WhisperModel(sys.argv[1], device="cpu", compute_type="int8", local_files_only=True); '
            'print("WHISPER-OK")')
        result = subprocess.run([str(python), '-I', '-B', '-c', whisper_script, str(runtime / 'whisper/model')],
                                capture_output=True, text=True, timeout=180, env=env, cwd=root)
        assert result.returncode == 0 and 'WHISPER-OK' in result.stdout, (result.stdout, result.stderr)
        assert (sam / 'sam2.1_hiera_small.pt').is_file()
        print('PASS offline Whisper model load')
        sam_script = (
            'import sys; sys.path[:0] = sys.argv[1:3]; import torch, sam2; '
            'print("SAM-OK cuda=" + str(torch.cuda.is_available()))')
        sites = [('CPU', sam / 'track-cpu'), ('standard', python.parent / 'Lib/site-packages')]
        installed = [(label, site) for label, site in sites if (site / 'torch/__init__.py').is_file()]
        assert installed, 'No SAM runtime includes PyTorch'
        for label, site in installed:
            track_env = {**env, 'PATH': str(site / 'torch/lib') + os.pathsep + env.get('PATH', '')}
            result = subprocess.run([str(python), '-I', '-B', '-c', sam_script, str(site), str(sam / 'repo')],
                                    capture_output=True, text=True, timeout=180, env=track_env, cwd=root)
            assert result.returncode == 0 and 'SAM-OK' in result.stdout, (result.stdout, result.stderr)
            print(f'PASS isolated SAM {label}: {result.stdout.strip()}')
    print('Verification completed. No main window or user project was opened.')
if __name__=='__main__':main()
