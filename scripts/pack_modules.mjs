// Generate the native field catalog from the firmware site's checked-in nanopb schema.
import {writeFile} from 'node:fs/promises';
import {resolve} from 'node:path';
import {pathToFileURL} from 'node:url';
const root = new URL('../',import.meta.url);
const site = process.argv[2] ? pathToFileURL(resolve(process.argv[2])+'/') : new URL('../trail-mate/site/',root);
const load = name => import(new URL(name,site));
const {MODULE_SCHEMA:schema} = await load('device/src/meshtastic-module-schema.js');
const {configModuleFieldLabel:label} = await load('i18n/config-module-labels.js');
const {isWebModuleField} = await load('device/src/config-module-web-scope.js');
const {moduleDuration} = await load('device/src/config-module-duration.js');
const {isModulePositionPrecision,positionPrecisionOptions} = await load('device/src/config-position-precision.js');
const locales = ['zh-Hans','en'];
const translate = fn => Object.fromEntries(locales.map(locale=>[locale,fn(locale)]));
function describe(name,path=[]) {
    return schema.messages[name].fields.map(field=>{
        const names=[...path,field.name];
        const {message,options,...definition}=field;
        const visible = isWebModuleField(names);
        return {...definition,visible,labels:translate(locale=>visible ? label(names,locale) : field.name),
            unit:moduleDuration(names,field)?.nativeUnit,
            precision:isModulePositionPrecision(names,field),
            choices:translate(locale=>isModulePositionPrecision(names,field)
                ? positionPrecisionOptions(locale,{map:true})
                : (options??[]).map(item=>({value:item.value,label:label([...names,item.name],locale,'option')}))),
            children:message?describe(message,names):[]};
    });
}
const catalog = describe(schema.root);
await writeFile(new URL('src/TrailMateCenter.Core/Protocol/ModuleSchema.json',root),JSON.stringify(catalog,null,2)+'\n');
console.log('Generated module descriptors:',catalog.length);
