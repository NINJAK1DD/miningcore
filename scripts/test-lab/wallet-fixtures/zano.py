#!/usr/bin/env python3
"""Private, disposable fixture; launched by with-wallets.py. Never use production data."""
import json,os,pathlib,socket,subprocess,time,urllib.request
import zano_hf7 as hf7
root=pathlib.Path(os.environ['MININGCORE_WALLET_LAB_ROOT']).resolve()
run=pathlib.Path(os.environ['MININGCORE_WALLET_RUN']);run.mkdir(mode=0o700)
def port():
    with socket.socket() as s:s.bind(('127.0.0.1',0));return s.getsockname()[1]
dp,wp=port(),port();processes=[]
bins=root/'zano-testnet-source/build-testnet-gcc12/src'
def start(name,args):
    p=subprocess.Popen(args,cwd=run,stdout=(run/(name+'.log')).open('w'),stderr=subprocess.STDOUT,stdin=subprocess.DEVNULL);processes.append(p);return p
def rpc(p,method,params=None):
    data={'jsonrpc':'2.0','id':'lab','method':method}
    if params is not None:data['params']=params
    req=urllib.request.Request(f'http://127.0.0.1:{p}/json_rpc',json.dumps(data).encode(),{'Content-Type':'application/json'})
    with urllib.request.build_opener(urllib.request.ProxyHandler({})).open(req,timeout=30) as r:response=json.load(r)
    if response.get('error'):raise RuntimeError(response['error'])
    return response.get('result')
def wait(call):
    end=time.monotonic()+60
    while time.monotonic()<end:
        try:return call()
        except (OSError,RuntimeError):time.sleep(.25)
    raise RuntimeError('readiness timeout')
def varint(n):
    b=bytearray()
    while n>=128:b.append((n&127)|128);n>>=7
    b.append(n);return b
try:
    tip=int(os.environ.get('MININGCORE_ZANO_LAB_HEIGHT','30'))
    if tip not in (30,850,1050,1080,hf7.LAB_TIP):
        raise ValueError('unsupported private Zano height')
    modern=tip==hf7.LAB_TIP
    data=run/'chain';data.mkdir()
    if modern:
        seed_hash=hf7.clone_seed(root,data)
    start('daemon',[str(bins/'zanod'),'--data-dir',str(data),'--log-dir',str(data),'--offline-mode','--no-console','--no-predownload','--disable-upnp','--disable-ntp','--rpc-ignore-offline','--rpc-bind-ip','127.0.0.1','--rpc-bind-port',str(dp),'--p2p-bind-ip','127.0.0.1','--p2p-bind-port',str(port())])
    def daemon(method,params=None):
        return rpc(dp,method,params or {})
    wait(lambda:daemon('getinfo'))
    if modern:
        hf7.require(hf7.verify_chain(daemon,hf7.HF7)==seed_hash, 'Seed tip changed')
    common=[str(bins/'simplewallet'),'--password','Lab-only-strong-password-291','--daemon-address',f'http://127.0.0.1:{dp}','--log-file',str(run/'wallet-internal.log'),'--no-white-list','--disable-tor-relay']
    subprocess.run(common+['--generate-new-wallet',str(run/'recipient.wallet'),'address'],stdout=(run/'recipient-create.log').open('w'),stderr=subprocess.STDOUT,timeout=30)
    assert (run/'recipient.wallet').exists()
    recipient_port=port()
    recipient_process=start('recipient',common+['--wallet-file',str(run/'recipient.wallet'),'--rpc-bind-ip','127.0.0.1','--rpc-bind-port',str(recipient_port),'--unsecure-no-auth'])
    recipient=wait(lambda:rpc(recipient_port,'getaddress'))['address']
    integrated=rpc(recipient_port,'make_integrated_address',{'payment_id':'0102030405060708'})['integrated_address']
    recipient_process.terminate();recipient_process.wait(timeout=20)
    if os.environ.get('MININGCORE_ZANO_GPU_LAB') == '1':
        # A second payment ID on the same wallet is not a second finder.
        second = run/'second.wallet'
        with (run/'second-create.log').open('w') as log:
            # Like the recipient above, this build can exit 1 after generation.
            # Require a fresh file, then reopen it and verify its own RPC identity.
            result = subprocess.run(common+['--generate-new-wallet',str(second),'address'],
                                    stdout=log,stderr=subprocess.STDOUT,timeout=30)
            if result.returncode not in (0,1) or not second.is_file():
                raise RuntimeError('Second disposable Zano wallet generation failed')
        second_port = port()
        second_process = start('second',common+['--wallet-file',str(second),'--rpc-bind-ip','127.0.0.1',
            '--rpc-bind-port',str(second_port),'--unsecure-no-auth'])
        second_address = wait(lambda:rpc(second_port,'getaddress'))['address']
        second_integrated = rpc(second_port,'make_integrated_address',{'payment_id':'0102030405060708'})['integrated_address']
        second_process.terminate()
        second_process.wait(timeout=20)
    subprocess.run(common+['--generate-new-wallet',str(run/'pool.wallet'),'address'],stdout=(run/'wallet-create.log').open('w'),stderr=subprocess.STDOUT,timeout=30)
    assert (run/'pool.wallet').exists()
    wallet_args=common+['--wallet-file',str(run/'pool.wallet'),'--rpc-bind-ip','127.0.0.1','--rpc-bind-port',str(wp),'--unsecure-no-auth']
    wallet=start('wallet',wallet_args)
    address=wait(lambda:rpc(wp,'getaddress'))['address']
    # Keep the default fast smoke test. Opt in to the pinned upstream
    # TESTNET activation heights without modifying consensus or the daemon.
    base=int(time.time())-86400-tip*120
    for height in range(hf7.HF7+1 if modern else 1,tip+1):
        template=rpc(dp,'getblocktemplate',{'wallet_address':address,'extra_text':'issue291-lab','pos_block':False})
        blob=bytearray.fromhex(template['blocktemplate_blob'])
        hf7.require(template['height']==height and int(template['difficulty'])==1,'Unexpected testnet work')
        offset=41
        while blob[offset]&128:offset+=1
        offset+=1;end=offset
        while blob[end]&128:end+=1
        blob[offset:end+1]=varint(base+height*120)
        for nonce in range(1000):
            blob[1:9]=nonce.to_bytes(8,'little')
            try:response=rpc(dp,'submitblock',[blob.hex()])
            except RuntimeError:continue
            if response.get('status')=='OK':break
        else:raise RuntimeError('Could not mine private block')
        if height == tip-12:
            pending_blob=blob.hex()
        print('Zano height',height,'difficulty',template['difficulty'],flush=True)
    hf7.require(recipient!=address,'Expected independent recipient')
    if modern:
        tip_hash=hf7.verify_chain(daemon,tip)
        def synced():
            if rpc(wp,'getbalance')['unlocked_balance'] < 10_000_000_000_000:
                raise RuntimeError('Waiting for HF7 funding')
            return True
        wait(synced)
    if os.environ.get('MININGCORE_ZANO_LAB_OVERSIZE') == '1':
        # Negative control on disposable, loopback-only funds. Never give this
        # wallet to another test after the ambiguous response.
        if tip not in (1080,hf7.LAB_TIP):
            raise RuntimeError('oversize probe requires isolated HF6 or HF7')
        def funded():
            if rpc(wp,'getbalance')['unlocked_balance'] < 1_000_000_000_000:
                raise RuntimeError('waiting for wallet scan')
            return True
        wait(funded)
        try:
            rpc(wp,'transfer',{'destinations':[{'address':recipient,'amount':10_000_000_000} for _ in range(33)],
                               'fee':10_000_000_000})
        except RuntimeError as error:
            response=error.args[0]
            if not isinstance(response,dict) or response.get('code') != -4:
                raise RuntimeError('unexpected wallet refusal') from None
        else:
            raise RuntimeError('wallet unexpectedly accepted excess outputs')
        print('Oversized transfer returned generic -4; no retry',flush=True)
        manifest={'zano':{'oversizeProbeOnly':True}}
    else:
        # Reopen the funded wallet and a distinct file behind the lab RPC
        # proxy. Only identity reads may be routed to the replacement.
        if rpc(wp,'store')['wallet_file_size'] <= 0:
            raise RuntimeError('wallet save not acknowledged')
        wallet.terminate();wallet.wait(timeout=20)
        start('wallet-reopened',wallet_args)
        if wait(lambda:rpc(wp,'getaddress'))['address'] != address:
            raise RuntimeError('wallet identity changed across restart')
        replacement_port=port()
        replacement=common.copy()
        replacement[replacement.index('--log-file')+1]=str(run/'replacement-internal.log')
        start('replacement',replacement+['--wallet-file',str(run/'recipient.wallet'),'--rpc-bind-ip','127.0.0.1','--rpc-bind-port',str(replacement_port),'--unsecure-no-auth'])
        if wait(lambda:rpc(replacement_port,'getaddress'))['address'] != recipient:
            raise RuntimeError('replacement wallet identity mismatch')
        self_integrated=rpc(wp,'make_integrated_address',{'payment_id':'0102030405060708'})['integrated_address']
        manifest={'zano':{'height':tip,'daemonPort':dp,'walletPort':wp,'address':address,'recipient':recipient,'integrated':integrated,'selfIntegrated':self_integrated}}
        manifest['zano']['replacementWalletPort']=replacement_port
        manifest['zano']['pendingBlob']=pending_blob
        if modern:
            wait(synced)
            manifest['zano'].update(hardFork=7,tipHash=tip_hash)
        if os.environ.get('MININGCORE_ZANO_GPU_LAB') == '1':
            if second_address in (recipient,address) or second_integrated == integrated:
                raise RuntimeError('GPU fixture requires independent finder keys')
            manifest['zano']['secondIntegrated'] = second_integrated
    (run/'manifest.json').write_text(json.dumps(manifest,indent=2));os.chmod(run/'manifest.json',0o600)
    print('MANIFEST',run/'manifest.json',flush=True)
    end=time.monotonic()+14400
    while time.monotonic()<end and not (run/'STOP').exists():time.sleep(1)
finally:
    for p in reversed(processes):
        if p.poll() is None:p.terminate()
    for p in processes:
        try:p.wait(timeout=15)
        except subprocess.TimeoutExpired:p.kill();p.wait()
