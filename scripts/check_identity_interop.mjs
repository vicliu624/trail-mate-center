// Run with the sibling website's pinned dependencies installed. Only dummy
// private bytes enter the archives. The temporary signing key stays in memory.
import {resolve} from 'node:path';
import {pathToFileURL} from 'node:url';
import {readFile,writeFile} from 'node:fs/promises';
const site = pathToFileURL(resolve(process.argv[2] || '../trail-mate/site') + '/');
const load = name => import(new URL(name, site));
const {Identity} = await load('node_modules/@reticulum/core/src/index.js');
const {encodeIdentityBackupPayload,identityBackupSigningBytes} = await load('device/src/identity-backup-payload.js');
const {encryptIdentityBackup,decryptIdentityBackup,clearDecryptedIdentityBackup} = await load('device/src/identity-backup-file.js');
const password = 'TMID test password';
const radio = await load('device/src/radio-identity.js');
for (const kind of [1,2]) {
    if (process.argv[3] === 'verify') {
        const file = await readFile(`.scratch/center-${kind}.tmrf`);
        const decoded = await radio.decryptRadioIdentityBackup(new Uint8Array(file),password);
        if (decoded.identity.kind !== kind || decoded.identity.privateKey[0] !== 8)
            throw Error('Wrong radio identity');
        radio.clearRadioIdentityBackup(decoded);
        console.log('Website accepted Center radio archive',kind);
        continue;
    }
    const identity = await Identity.generate();
    const sourceAuthor = await identity.getPublicKey();
    const privateKey = new Uint8Array(kind === 1 ? 64 : 32).fill(8);
    if (kind === 2) privateKey[31] = 64;
    const payload = radio.encodeRadioIdentityBackupPayload({kind,publicKey:new Uint8Array(32).fill(9),
        privateKey,sourceAuthor,authorGeneration:3,radioGeneration:0,
        exportSession:new Uint8Array(16),exportRequest:new Uint8Array(16)});
    const signature = await identity.sign(radio.radioIdentityBackupSigningBytes(payload));
    const file = await radio.encryptRadioIdentityBackup([payload,signature],
        {verified:true,publicKey:sourceAuthor,generation:3},password);
    await writeFile(`.scratch/site-${kind}.tmrf`,file);
}
for (const format of [0,1]) {
    if (process.argv[3] === 'verify') {
        const file = await readFile(`.scratch/center-${format}.tmid`);
        const decoded = await decryptIdentityBackup(new Uint8Array(file),password);
        if (decoded.identity.format !== format || decoded.identity.privateKey.some(b => b !== 7))
            throw Error('Wrong identity');
        clearDecryptedIdentityBackup(decoded);
        console.log('Website accepted Center archive',format);
        continue;
    }
    const identity = await Identity.generate();
    const publicKey = await identity.getPublicKey();
    const prefix = (await Identity.fullHash(new TextEncoder().encode('lxmf.delivery'))).slice(0,10);
    const delivery = await Identity.truncatedHash(Uint8Array.from([...prefix,...identity.identityHash]));
    const payload = encodeIdentityBackupPayload({format,publicKey,privateKey:new Uint8Array(format ? 64 : 96).fill(7),
        identityHash:identity.identityHash,delivery,generation:3});
    const signature = await identity.sign(identityBackupSigningBytes(payload));
    const file = await encryptIdentityBackup([payload,signature],{verified:true,publicKey,generation:3},password);
    await writeFile(`.scratch/site-${format}.tmid`,file);
}
