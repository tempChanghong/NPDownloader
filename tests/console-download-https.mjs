import { once } from 'node:events';
import { readFileSync, createReadStream, writeFileSync } from 'node:fs';
import { createServer } from 'node:https';
import { X509Certificate } from 'node:crypto';
import { spawn } from 'node:child_process';
import { join } from 'node:path';
import assert from 'node:assert/strict';

const [fixture, out, testExe] = process.argv.slice(2);
const manifest = JSON.parse(readFileSync(join(fixture, 'console-release.json'), 'utf8').replace(/^\uFEFF/, ''));
assert.match(manifest.fileName, /^NPEduConsole-[0-9A-Za-z.+-]+-win-x64\.zip$/);
const packagePath = join(fixture, manifest.fileName);
const cert = readFileSync(join(out, 'server.pem'));
const key = readFileSync(join(out, 'server.key'));
const base = '/site/downloads/npeduconsole/';
const allowedModes = new Set(['good', 'bad-package', 'slow', 'disconnect', 'withdrawn', 'withdraw-during-download', 'redirect', 'invalid-manifest']);
const traffic = [];
let mode = 'good';
const server = createServer({cert,key}, (req,res)=>{
    if (req.url.startsWith('/mode/') && allowedModes.has(req.url.slice('/mode/'.length))) {
        mode = req.url.slice('/mode/'.length);
        res.end('OK');
        return;
    }
    traffic.push({path:req.url,mode});
    if (req.url === base + 'console-release.json') {
        if (mode === 'withdrawn') { res.writeHead(404).end();return; }
        if (mode === 'redirect') {
            res.writeHead(302,{Location: base + 'should-not-follow'}).end();return;
        }
        const data=mode==='invalid-manifest' ? {...manifest,fileName:'../wrong.zip'}:manifest;
        res.writeHead(200,{'Content-Type':'application/json'}).end(JSON.stringify(data));
        return;
    }
    if (req.url !== base + manifest.fileName) {res.writeHead(404).end();return;}
    res.writeHead(200,{'Content-Type':'application/zip','Content-Length':manifest.sizeBytes});
    if (mode==='withdraw-during-download') mode='withdrawn';
    if (mode==='bad-package') res.write(Buffer.from([0]));
    const disconnect=mode==='disconnect', slow=mode==='slow' || disconnect;
    const source=createReadStream(packagePath, mode==='bad-package' ? {start:1} : slow ? {end:131071} : {});
    source.on('error',()=>res.destroy());
    res.on('close',()=>source.destroy());
    source.pipe(res,{end:!slow});
    if (disconnect) source.on('end',()=>res.destroy());
});

try {
    server.listen(0,'127.0.0.1');
    await once(server,'listening');
    const fingerprint=new X509Certificate(cert).fingerprint256.replaceAll(':','').toLowerCase();
    const child=spawn(testExe,['--console-download-https',`https://127.0.0.1:${server.address().port}/`,
        fingerprint,packagePath,out],{windowsHide:true,stdio:'inherit'});
    const [code]=await once(child,'close');
    assert.equal(code,0,'Console download fixture failed');
    assert.equal(traffic.filter(entry=>entry.path===base+manifest.fileName).length,6);
    assert.ok(!traffic.some(entry=>entry.path===base+'should-not-follow' ||
        entry.mode==='withdrawn' && entry.path===base+manifest.fileName));
    console.log('PASS no ZIP request after known withdrawal or destination collision; no redirect followed');
} finally {
    server.closeAllConnections();
    server.close();
    writeFileSync(join(out,'traffic.json'),JSON.stringify(traffic,null,2));
}
