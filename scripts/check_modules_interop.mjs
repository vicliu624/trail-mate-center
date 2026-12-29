import {resolve} from 'node:path';
import {pathToFileURL} from 'node:url';
import {mkdir,readFile,writeFile} from 'node:fs/promises';
import assert from 'node:assert/strict';
const site=pathToFileURL(resolve(process.argv[2] || '../trail-mate/site')+'/');
const load=name=>import(new URL('device/src/'+name+'.js',site));
const {TmsDocument}=await load('tms-document');
const {readMeshtasticModule,replaceMeshtasticModule}=await load('meshtastic-module-document');
const {readStructuredModule,updateStructuredModuleField,editStructuredModuleRow}=await load('meshtastic-module-model');
const {protobufBytesField,protobufVarintField}=await load('module-protobuf-wire');
const unknown=[0xd0,0x05,0x81,0x00];
await mkdir('.scratch',{recursive:true});
if(process.argv[3]==='verify'){
    const document=new TmsDocument(new Uint8Array(await readFile('.scratch/center-module.tms')));
    const model=readStructuredModule(readMeshtasticModule(document));
    const get=(model,name)=>model.fields.find(f=>f.name===name).value;
    assert.equal(get(get(model,'mqtt'),'address'),'山顶.local');
    assert.equal(get(get(model,'paxcounter'),'wifi_threshold'),-78);
    assert.equal(get(get(model,'paxcounter'),'ble_threshold'),-88);
    const pins=get(get(model,'remote_hardware'),'available_pins');
    assert.equal(pins.length,2);
    assert.equal(get(pins[0],'gpio_pin'),15);
    assert.equal(get(pins[1],'name'),'Relay');
    assert.deepEqual([...model.unknown[0]],unknown);
    assert.equal(document.get('device.node_name').value,'Example');
    console.log('Website verified Center module edits, negative values, pin rows, BLE and unknown bytes');
}else{
    const template='TMSET7\nschema.version=u16:7\ndocument.kind=enum:working\ndevice.node_name=str:Example\n'+
        'mt_module.format=str:pb-v1\nmt_module.size=u16:2\nmt_module.chunk_count=u8:3\nmt_module.chunk.0=b64:QAE=\n'+
        'mt_module.chunk.1=b64:\nmt_module.chunk.2=b64:\nEND\n';
    const raw=Uint8Array.from([64,1,...unknown,...protobufBytesField(91,new Uint8Array(468).fill(11))]);
    let doc=replaceMeshtasticModule(new TmsDocument(new TextEncoder().encode(template)),raw);
    doc=updateStructuredModuleField(doc,['mqtt','address'],'test');
    doc=updateStructuredModuleField(doc,['paxcounter','wifi_threshold'],-70);
    doc=updateStructuredModuleField(doc,['paxcounter','ble_threshold'],-88);
    doc=editStructuredModuleRow(doc,['remote_hardware','available_pins'],0,{action:'insert',values:{gpio_pin:14,name:'Demo'}});
    await writeFile('.scratch/site-module.tms',doc.serialize());
    console.log('Website generated three-chunk fixture',readMeshtasticModule(doc).length);
}
