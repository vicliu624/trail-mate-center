// Create offline test vectors from the sibling website with an ephemeral signer.
import {resolve} from 'node:path';
import {pathToFileURL} from 'node:url';
import {writeFile} from 'node:fs/promises';
const site=pathToFileURL(resolve(process.argv[2]||'../trail-mate/site')+'/');
const load=path=>import(new URL(path,site));
const {Identity}=await load('node_modules/@reticulum/core/src/index.js');
const {encode}=await load('geocaching/src/protocol.js');
const {zipSync,unzipSync}=await load('node_modules/fflate/esm/index.mjs');
const {encodeTrackManifest,trackManifestSigningBytes}=await load('tracks/src/manifest.js');
const {exportTrackPackageArchive,readTrackPackageArchive}=await load('tracks/src/package-archive.js');
const signer=await Identity.generate(),author=await signer.getPublicKey();
const kml=new TextEncoder().encode('<kml xmlns="http://www.opengis.net/kml/2.2"><Placemark><LineString><coordinates>1,2 1.001,2.001</coordinates></LineString></Placemark></kml>');
const resource=Uint8Array.of(1,2,3,4);
const hash=await Identity.fullHash(kml),imageHash=await Identity.fullHash(resource);
const output={};
for(const version of [1,2]){
 const record=[version,author,new Uint8Array(16).fill(2),0,1,null,0,100,100,'Peak 山','',[10000000,20000000,10010000,20010000],[157,null,null,2],[hash,kml.length,'application/vnd.google-earth.kml+xml',1]];
 let index;
 if(version===2){
    index=encode([1,hash,kml.length,[['image',imageHash,resource.length,'image/png','images/a.png',0,1],
       ['optional',await Identity.fullHash(Uint8Array.of(5)),1,'image/png','images/b.png',0,0]]]);
    record.push([0,['trail'],0,0,0,0,0,null],[await Identity.fullHash(index),index.length,2,1]);
 }
 const manifest=encodeTrackManifest(record);
 const signed=[manifest,await signer.sign(trackManifestSigningBytes(manifest))];
 const result=await exportTrackPackageArchive({signed,kml,attachmentIndex:index,attachmentFiles:index?[{id:'image',content:resource}]:[]});
 const checked=await readTrackPackageArchive(result.bytes);
 output['v'+version]=Buffer.from(result.bytes).toString('base64');
 console.log(version,checked.info.objectId,checked.info.revisionHash);
 if(version===2){
    const files=unzipSync(result.bytes);
    const path=Object.keys(files).find(name=>name.startsWith('resources/'));
    for(const [key,name] of Object.entries({kml:'track.kml',signature:'signed-manifest.cmp',index:'attachment-index.cmp',resource:path})){
       const modified=files[name].slice();
       modified[modified.length-1]^=1;
       output[key]=Buffer.from(zipSync({...files,[name]:modified},{level:0})).toString('base64');
    }
    delete files[path];
    output.missing=Buffer.from(zipSync(files,{level:0})).toString('base64');
 }
}
await writeFile(new URL('../tests/TrailMateCenter.Tests/Fixtures/SignedTracks.json',import.meta.url),JSON.stringify(output,null,2)+'\n');
