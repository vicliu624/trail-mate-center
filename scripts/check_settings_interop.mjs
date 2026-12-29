import {resolve} from 'node:path';
import {pathToFileURL} from 'node:url';
import {readFile,writeFile,mkdir} from 'node:fs/promises';
const site = pathToFileURL(resolve(process.argv[2] || '../trail-mate/site') + '/');
const {encryptConfigBackup,decryptConfigBackupDetails} = await import(new URL('device/src/config-backup.js',site));
const {TmsDocument} = await import(new URL('device/src/tms-document.js',site));
const password='Center config test';
await mkdir('.scratch',{recursive:true});
if (process.argv[3] === 'verify') {
    const data = new Uint8Array(await readFile('.scratch/center.tmbak'));
    const {document,source} = await decryptConfigBackupDetails(data,password);
    if (document.get('device.node_name').value !== '山 B' || document.get('wifi.profile_count').value !== 2 ||
        document.get('wifi.profile.0.ssid').value !== 'Hill' || source.version !== 1)
        throw Error('Unexpected settings');
    console.log('Website accepted Center settings and ordered Wi-Fi profiles');
} else {
    const text='TMSET7\nschema.version=u16:7\ndocument.kind=enum:working\ndevice.node_name=str:%E5%B1%B1%20B\n'+
        'wifi.profile_count=u8:2\nwifi.profile.0.ssid=str:Hill\nwifi.profile.0.password=str:demo\n'+
        'wifi.profile.1.ssid=str:River\nwifi.profile.1.password=str:sample\nEND\n';
    const document = new TmsDocument(new TextEncoder().encode(text));
    const source = {createdAt:new Date().toISOString(),model:'Test',firmware:'test'};
    await writeFile('.scratch/site.tmbak',await encryptConfigBackup(document,password,{source}));
    console.log('Website settings fixture created');
}
