// Use the same field descriptors and translations as the checked-out device web app.
import { readFile, writeFile } from 'node:fs/promises';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { resolve } from 'node:path';
const root = new URL('../', import.meta.url);
const source = process.argv[2] ? pathToFileURL(resolve(process.argv[2]) + '/') : new URL('../trail-mate/', root);
const { configurationField } = await import(new URL('site/device/src/config-schema.js', source));
const { configurationPresentation } = await import(new URL('site/device/src/config-field-presentation.js', source));
const fields = new Map();
const aliases = { boolean:'bool', text:'str', blob:'b64', enumeration:'enum' };
function register(key, type) {
    if (!/^[a-z0-9_.-]+$/.test(key)) return;
    fields.set(key, aliases[type] ?? type);
}
for (const path of ['modules/core_sys/src/app/tms_config_codec.cpp','modules/core_sys/include/app/tms_settings_records.h',
    'modules/core_sys/include/app/reticulum_network_records.h','platform/esp/arduino_common/src/app_config_tms_settings_extension.cpp']) {
    const cpp = await readFile(new URL(path, source), 'utf8');
    for (const [,type,key] of cpp.matchAll(/(?:encoder|writer)\.(\w+)\("([\w.]+)",/g)) register(key,type);
    for (const [,group,type,key] of cpp.matchAll(/TMS_(MESH|MQTT)_VALUE\((\w+), "(\w+)"/g))
        for (const prefix of group === 'MESH' ? ['mt.','mc.base.','rt.'] : ['mt.mqtt.','mc.mqtt.']) register(prefix+key,type);
    for (const [,key,type] of cpp.matchAll(/"([\w.]+%u\.\w+)"[^;]+;\s*(?:if \(!|ok = (?:ok && )?)(?:encoder|writer)\.(\w+)\(key,/g))
        for (let i=0; i<8; ++i) register(key.replace('%u',String(i)),type);
}
for (const key of ['mt','mc.base','rt'])
    for (const ch of ['primary','secondary']) register(key+'.'+ch+'_psk','b64');
for (let i=0; i<6; ++i)
    for (const part of ['network_name','passphrase','ifac_size'])
        register('rt.net.interface.'+i+'.'+part,part==='ifac_size'?'u16':'str');
const result = {};
for (const [key,type] of [...fields].sort(([a],[b])=>a.localeCompare(b,'en'))) {
    const localized = {};
    for (const locale of ['en','zh-Hans']) {
        const spec = configurationField({key,type},configurationPresentation(key,locale),undefined,{firmwareCapabilities:0xffff});
        const options = (spec.options ?? []).map(({label,value})=>({label:String(label),value:String(value)}));
        localized[locale] = {label:spec.label,help:spec.help,options};
        if (locale === 'en') result[key] = {type,range:spec.range,maxBytes:spec.maxBytes,readOnly:!!spec.readOnly,
            secret:!!spec.secret,custom:!!spec.allowCustom,localized};
    }
}
for (const key of ['device.node_name','mc.channel.0.key','mt.modem_preset','gps.mode','ui.display.brightness'])
    if (!result[key]) throw Error('Missing firmware field '+key);
await writeFile(fileURLToPath(new URL('src/TrailMateCenter.App/Resources/Settings.json',root)), JSON.stringify(result,null,2)+'\n');
console.log('Generated',fields.size,'TMSET7 field descriptors');
