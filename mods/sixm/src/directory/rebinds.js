(() => {
'use strict';
const $=id=>document.getElementById(id), root=$('rebinds'), body=$('bindRows'), status=$('bindStatus');
let model=null,draft=[],saved=[],pending=false,epoch=0,voiceSaved=null,npSaved=null,section='voice';
const voiceFields=['voiceEnabled','voiceHot','voiceNoise','voiceMic','voiceOutput'];
function fill(id,min,max,defaultValue){
  const picker=$(id);picker.replaceChildren();
  for(let n=min;n<=max;n+=25){
    const option=document.createElement('option');option.value=n;option.textContent=n+'%'+(n===defaultValue?'（默认）':'');
    picker.append(option);
  }
}
const voiceSnapshot=()=>({hotMic:$('voiceHot').value==='on',enabled:$('voiceEnabled').value==='on',noiseSuppression:$('voiceNoise').value==='on',mic:Number($('voiceMic').value),output:Number($('voiceOutput').value)});
const voiceDirty=()=>!!voiceSaved&&Object.entries(voiceSnapshot()).some(([key,value])=>value!==voiceSaved[key]);
function loadVoice(p){
  $('voiceHot').value=p.hotMic?'on':'off';$('voiceEnabled').value=p.enabled?'on':'off';$('voiceNoise').value=p.noiseSuppression===false?'off':'on';$('voiceMic').value=p.mic;$('voiceOutput').value=p.output;
}
const npSnapshot=()=>({shown:$('npShown')?.value==='on',range:Number($('npRange')?.value||120)});
const npDirty=()=>!!npSaved&&Object.entries(npSnapshot()).some(([k,v])=>v!==npSaved[k]);
function loadNameplates(n){
  if(!n||!$('npShown'))return;
  $('npShown').value=n.shown===false?'off':'on';
  const r=String(n.range||120);
  if($('npRange')){$('npRange').value=[...$('npRange').options].some(o=>o.value===r)?r:'120';}
}
function selectSection(next){
  section=next;
  for(const [key,button,panel] of [['voice','voiceTab','voicePanel'],['controls','controlsTab','controlsPanel']]){
    $(button).setAttribute('aria-pressed',String(next===key));$(panel).hidden=next!==key;
  }
  text(next==='voice'?'语音设置会保存在这台电脑上。':'选一个按键或手柄键，然后保存。');
  buttons();
}
const snapshot=()=>draft.map(r=>({id:r.id,key:r.key,pad:r.pad}));
const dirty=()=>JSON.stringify(snapshot())!==JSON.stringify(saved);
function text(message){status.textContent=message;}
function buttons(){ $('bindSave').disabled=pending||!dirty();$('bindReset').disabled=pending;$('voiceSave').disabled=pending||!voiceDirty();$('voiceReset').disabled=pending||!voiceSaved;$('voiceTab').disabled=!voiceSaved||pending;$('controlsTab').disabled=pending;for(const id of voiceFields)$(id).disabled=pending||!voiceSaved;$('voiceHot').disabled=pending||!voiceSaved||$('voiceEnabled').value!=='on';if($('npSave'))$('npSave').disabled=pending||!npDirty();if($('npShown'))$('npShown').disabled=pending||!npSaved;if($('npRange'))$('npRange').disabled=pending||!npSaved; }
function draw(){
  body.replaceChildren();let group;
  for(const row of draft){
    if(group!==row.group){group=row.group;const heading=document.createElement('h2');heading.textContent=group;body.append(heading);}
    const line=document.createElement('div');line.className='bindRow';
    const label=document.createElement('label');label.textContent=row.label;label.htmlFor='key-'+row.id;line.append(label);
    for(const [field,list,caption] of [['key',model.keys,'键盘'],['pad',model.pads,'手柄']]){
      const picker=document.createElement('select');picker.id=field+'-'+row.id;
      picker.setAttribute('aria-label',row.label+' ('+caption+')');
      for(const [id,name] of list){const option=document.createElement('option');option.value=id;option.textContent=name;picker.append(option);}
      picker.value=row[field];picker.onchange=()=>{row[field]=Number(picker.value);text('有未保存的修改');buttons();};
      line.append(picker);
    }
    body.append(line);
  }
  buttons();
}
async function request(route,data={}){
  if(pending)return false;
  pending=true;const same=++epoch;buttons();
  try{
    const res=await fetch('/'+route,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(data)});
    const reply=await res.json();
    if(same!==epoch||!model)return false;
    if(!reply?.ok){text(reply?.error||'Could not apply changes.');return false;}
    return true;
  }catch(_){if(same===epoch)text('Could not reach SixM. Try again.');return false;}
  finally{if(same===epoch){pending=false;buttons();}}
}
$('bindSave').onclick=async()=>{
  if(!dirty())return;
  const payload=snapshot();
  if(await request('bindings-save',{rows:payload})){saved=payload;text('按键已保存在本机。');buttons();}
};
$('bindReset').onclick=()=>{
  for(const r of draft){r.key=r.defaultKey;r.pad=r.defaultPad;}
  draw();$('bindReset').focus();text('已选中默认值，点保存后生效。');
};
function close(){void request('close');}
$('bindCancel').onclick=close;$('settingsClose').onclick=close;
$('voiceTab').onclick=()=>selectSection('voice');$('controlsTab').onclick=()=>selectSection('controls');
for(const id of voiceFields)$(id).onchange=()=>{text('语音设置有改动，尚未保存');buttons();};
$('voiceSave').onclick=async()=>{
  if(!voiceDirty())return;
  const payload=voiceSnapshot();
  if(await request('voice-save',{...payload,previousHot:!!voiceSaved.hotMic})){voiceSaved=payload;text('语音设置已保存。');buttons();}
};
$('voiceReset').onclick=()=>{loadVoice(model.voice.defaults);text('已选中默认值，点保存后生效。');buttons();};
if($('npShown'))$('npShown').onchange=()=>{text('名牌设置有改动，尚未保存');buttons();};
if($('npRange'))$('npRange').onchange=()=>{text('名牌设置有改动，尚未保存');buttons();};
if($('npSave'))$('npSave').onclick=async()=>{
  if(!npDirty())return;
  const payload=npSnapshot();
  if(await request('nameplates-save',payload)){npSaved=payload;text('头顶名牌设置已保存。');buttons();}
};
window.addEventListener('keydown',e=>{
  if(root.hidden||e.isComposing||e.key!=='Escape')return;
  e.preventDefault();e.stopImmediatePropagation();if(!e.repeat)close();
},true);
window.SixMPad?.bind(root,{
  preferred:()=>$(section==='voice'?'voiceTab':'controlsTab'),back:close,
  handle(action,active){
    const tabs=[$('voiceTab'),$('controlsTab'),$('settingsClose')].filter(el=>!el.disabled);
    if(tabs.includes(active)&&(action==='left'||action==='right')){
      tabs[(tabs.indexOf(active)+(action==='right'?1:tabs.length-1))%tabs.length]?.focus();
      return true;
    }
    if(section==='voice'){
      const fields=[...voiceFields.map($),$('voiceReset'),$('voiceSave')].filter(el=>!el.disabled);
      if(action==='up'||action==='down'){
        const i=fields.indexOf(active);
        if(i<0){if(action==='down')fields[0]?.focus();}
        else if(i===0&&action==='up')$('voiceTab').focus();
        else fields[i+(action==='down'?1:-1)]?.focus();
        return true;
      }
      if(active?.tagName==='SELECT'&&(action==='left'||action==='right')){
        const i=Math.min(active.options.length-1,Math.max(0,active.selectedIndex+(action==='right'?1:-1)));
        if(i!==active.selectedIndex){active.selectedIndex=i;active.dispatchEvent(new Event('change'));}
        return true;
      }
      if(action==='secondary'&&!$('voiceSave').disabled){$('voiceSave').click();return true;}
      return false;
    }
    if(action==='up'||action==='down'){
      const select=[...body.querySelectorAll('select')],i=select.indexOf(active);
      if(i<0){if(action==='down')select[0]?.focus();}else if(i<2&&action==='up')$('controlsTab').focus();else if(i+(action==='down'?2:-2)>=select.length)$('bindCancel').focus();
      else {const el=select[Math.max(i%2,i+(action==='down'?2:-2))];el?.focus();el?.scrollIntoView({block:'nearest'});}
      return true;
    }
    if(action==='secondary'&&!$('bindSave').disabled){$('bindSave').click();return true;}
    return false;
  },
});
Object.defineProperty(window,'SixMRebinds',{value:Object.freeze({
  show(data){
    if(!Array.isArray(data.rows)||!Array.isArray(data.keys)||!Array.isArray(data.pads))return;
    // Model echoes after save must not overwrite a player's newer unsaved draft.
    if(model&&!root.hidden)return;
    model=data;draft=data.rows.map(r=>({...r}));saved=snapshot();pending=false;epoch++;
    voiceSaved=data.voice?.current||null;
    if(voiceSaved){fill('voiceMic',50,400,data.voice.defaults.mic);fill('voiceOutput',0,200,data.voice.defaults.output);loadVoice(voiceSaved);}
    npSaved=data.nameplates?{shown:data.nameplates.shown!==false,range:Number(data.nameplates.range||120)}:{shown:true,range:120};
    loadNameplates(npSaved);
    draw();body.scrollTop=0;selectSection(voiceSaved&&!data.controlsFirst?'voice':'controls');
    $(section==='voice'?'voiceTab':'controlsTab').focus();
  },
  hide(){model=null;draft=[];saved=[];voiceSaved=null;npSaved=null;pending=false;epoch++;body.replaceChildren();},
})});
})();
