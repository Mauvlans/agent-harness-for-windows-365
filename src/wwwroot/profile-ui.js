// Presenter profile: theme, session preferences and saved prompts (Saved prompts page + the chips under the chat).
import { el, icon, iconButton, confirmDialog } from "/shell.js?v=fluent-20261230-1";
export function setupProfiles({state,api,authorized,hasWriteAccess,text,render,applyTheme,go}) {
 const $=id=>document.getElementById(id);let profile=null,saving=null;
 // Settings edits made vs. edits saved or discarded; while they differ, redraws leave the form alone.
 let edits=0,settled=0;
 const CHIPS=3;
 async function read() {
  const epoch=state.epoch;
  try {
   const value=await api('/ui/profile');
   if(epoch!==state.epoch || !authorized() || !Array.isArray(value.prompts) || !['system','light','dark'].includes(value.theme)) return;
   profile=value;
   let local;try{local=localStorage.getItem('studio.theme');}catch{}
   if(!local)applyTheme(value.theme);
   renderPrompts();renderSettings();render();
  }catch{text('prompt-status','Saved prompts unavailable. Reconnect to retry.');}
  try {
   const a=await api('/ui/profile/account');if(epoch!==state.epoch || !authorized())return;
   text('account-name',a.displayName || state.me.displayName || 'Presenter');text('account-upn',a.upn || '');text('account-org',a.organization || '');
   text('org-text',a.organization || '');$('org-name').hidden=!a.organization;
   const initials=(a.displayName || state.me.displayName || 'Presenter').split(/\s+/).map(s=>s[0]).slice(0,2).join('').toUpperCase();
   for(const id of ['account-avatar','card-avatar']) text(id,initials);
   if(a.photoUrl==='/ui/profile/photo') {
    // One load feeds both avatars; browser's private cache survives ordinary reconnects.
    const img=new Image();img.alt='';img.onload=()=>{if(epoch===state.epoch && authorized())for(const id of ['account-avatar','card-avatar'])$(id).replaceChildren(img.cloneNode());};img.src=a.photoUrl;
   }
  }catch{}
 }
 async function save(changes) {
  const epoch=state.epoch;
  // Theme and settings merge into the latest profile, so they wait their turn. A prompt list is built from the current one, so it can't.
  while(saving && !changes.prompts)await saving;
  if(!profile || saving || epoch!==state.epoch || !hasWriteAccess())throw Error('Reconnect before saving settings.');
  let done;saving=new Promise(r=>{done=r;});
  try{const saved=await api('/ui/profile',{method:'PUT',body:{...profile,...changes}});if(epoch!==state.epoch || !authorized())throw Error('Account changed.');profile=saved;renderPrompts();renderSettings();render();return saved;}
  catch(e){throw Error(e.status===409?'Settings changed in another tab. Reconnect, then try again.':'Save not confirmed. Reconnect before trying again.');}finally{saving=null;done();}
 }
 // ---- theme: account card select and Settings > Appearance stay in sync ----
 async function chooseTheme(value){applyTheme(value);try{localStorage.setItem('studio.theme',value);}catch{}syncTheme();if(profile)try{await save({theme:value});}catch(e){text('account-notice',e.message);text('settings-status',e.message);}}
 function syncTheme(){const v=document.documentElement.dataset.theme||'system';for(const r of document.querySelectorAll('input[name=theme-choice]'))r.checked=r.value===v;}
 $('theme').addEventListener('change',()=>chooseTheme($('theme').value));
 for(const r of document.querySelectorAll('input[name=theme-choice]'))r.addEventListener('change',()=>{if(r.checked){$('theme').value=r.value;chooseTheme(r.value);}});
 syncTheme();
 // ---- chips under the chat ----
 function insert(p,run=false){if(!hasWriteAccess() || $('message').disabled)return;go('session');$('message').value=p.text;$('prompt-picker').hidden=true;render();$('message').focus();if(run)$('composer').requestSubmit();}
 function button(p){const b=document.createElement('button');b.type='button';b.textContent=p.title;b.title='Click to insert · Shift-click to run';b.onclick=e=>insert(p,e.shiftKey);return b;}
 // ---- Saved prompts page ----
 function renderPrompts(){
  const list=profile?.prompts || [];
  $('prompt-chips').replaceChildren(...list.slice(0,CHIPS).map(button));
  $('all-prompts').hidden=!profile;
  $('nav-prompts-count').hidden=!profile;$('nav-prompts-count').textContent=String(list.length);
  $('new-prompt').disabled=!profile || !hasWriteAccess();
  const q=$('prompts-search').value.trim().toLowerCase(),order=$('prompts-sort').value;
  let rows=list.map((p,i)=>({...p,i})).filter(p=>`${p.title} ${p.text}`.toLowerCase().includes(q));
  if(order==='az')rows.sort((a,b)=>a.title.localeCompare(b.title));if(order==='za')rows.sort((a,b)=>b.title.localeCompare(a.title));
  const write=!!profile && hasWriteAccess();
  $('prompt-list').replaceChildren(...rows.map(p=>el('tr',{},
   el('td',{class:'num muted',text:String(p.i+1)}),
   el('td',{},el('b',{text:p.title}),p.i<CHIPS?el('span',{class:'sub',text:'Shown as a chip'}):null),
   el('td',{class:'hide-narrow'},el('span',{class:'clamp',text:p.text})),
   el('td',{},el('div',{class:'acts'},
    iconButton('play',`Run ${p.title}`,()=>insert(p,true),!write),
    iconButton('edit',`Edit ${p.title}`,()=>edit(p),!write),
    iconButton('arrow_up',`Move ${p.title} up`,()=>move(p.i,-1),!write || order!=='order' || p.i===0),
    iconButton('arrow_down',`Move ${p.title} down`,()=>move(p.i,1),!write || order!=='order' || p.i===list.length-1),
    iconButton('delete',`Delete ${p.title}`,()=>remove(p),!write))))));
  if(!rows.length)$('prompt-list').replaceChildren(el('tr',{},el('td',{colspan:'4',class:'empty',text:!profile?'Saved prompts load after you sign in.':list.length?'No prompts match.':'No saved prompts yet. Choose New prompt to add one.'})));
  if(profile)text('prompt-status',`${rows.length} of ${list.length} prompts`);
 }
 async function move(i,d){const list=[...profile.prompts];[list[i+d],list[i]]=[list[i],list[i+d]];try{await save({prompts:list});}catch(e){text('prompt-status',e.message);}}
 async function remove(p){if(!(await confirmDialog({title:`Delete “${p.title}”?`,detail:'This saved prompt is removed from your profile.'})))return;try{await save({prompts:profile.prompts.filter(x=>x.id!==p.id)});$('prompts-dialog').close();}catch(e){text('prompt-status',e.message);}}
 function counts(){text('prompt-title-count',`${$('prompt-title').value.length} / 80`);text('prompt-text-count',`${$('prompt-text').value.length.toLocaleString()} / 8,000`);}
 function edit(p){
  if(!profile || !hasWriteAccess())return;
  $('prompt-form').reset();$('prompt-id').value=p?.id || '';$('prompt-title').value=p?.title || '';$('prompt-text').value=p?.text || '';
  text('prompt-dialog-title',p?'Edit prompt':'New prompt');$('delete-prompt').hidden=!p;text('prompt-form-status','');counts();
  $('prompts-dialog').showModal();$('prompt-title').focus();
 }
 $('prompt-title').addEventListener('input',counts);$('prompt-text').addEventListener('input',counts);
 $('prompts-search').addEventListener('input',renderPrompts);$('prompts-sort').addEventListener('change',renderPrompts);
 $('message').addEventListener('input',()=>{const v=$('message').value;$('prompt-picker').hidden=!v.startsWith('/') || !profile;$('prompt-picker').replaceChildren();if(!$('prompt-picker').hidden)for(const p of profile.prompts.filter(p=>p.title.toLowerCase().includes(v.slice(1).toLowerCase())))$('prompt-picker').append(button(p));});
 $('new-prompt').onclick=()=>edit(null);
 $('close-prompts').onclick=()=>$('prompts-dialog').close();
 $('cancel-prompt').onclick=()=>$('prompts-dialog').close();
 $('delete-prompt').onclick=()=>{const p=profile?.prompts.find(x=>x.id===$('prompt-id').value);if(p)remove(p);};
 $('prompt-form').onsubmit=async e=>{e.preventDefault();if(!profile||saving)return;const id=$('prompt-id').value||crypto.randomUUID(),p={id,title:$('prompt-title').value.trim(),text:$('prompt-text').value.trim()};if(!p.title||!p.text){text('prompt-form-status','Add a name and a prompt.');return;}const list=profile.prompts.some(x=>x.id===id)?profile.prompts.map(x=>x.id===id?p:x):[...profile.prompts,p];try{await save({prompts:list});$('prompts-dialog').close();text('prompt-status','Saved.');}catch(e){text('prompt-form-status',e.message);}};
 // ---- Settings page ----
 function renderSettings(){if(!profile)return;if(edits===settled){$('auto-start').checked=profile.autoStart;$('idle-minutes').value=profile.idleMinutes;}syncTheme();}
 for(const id of ['auto-start','idle-minutes'])$(id).addEventListener('input',()=>{edits++;});
 $('open-settings').onclick=()=>{$('account-card').hidden=true;$('account-button').setAttribute('aria-expanded','false');go('settings');};
 $('close-settings').onclick=()=>{settled=edits;renderSettings();text('settings-status','');};
 $('settings-form').onsubmit=async e=>{e.preventDefault();if(!profile){text('settings-status','Settings unavailable. Reconnect to retry.');return;}const saved=edits;try{await save({autoStart:$('auto-start').checked,idleMinutes:Number($('idle-minutes').value)});settled=saved;renderSettings();text('settings-status','Saved.');render();}catch(e){text('settings-status',e.message);}};
 return {read,get autoStart(){return profile?.autoStart ?? false;},renderPrompts,clear(){profile=null;settled=edits;renderPrompts();for(const id of ['account-name','account-upn','account-org','account-notice','prompt-status','settings-status'])text(id,'');for(const id of ['account-avatar','card-avatar'])text(id,'?');$('org-name').hidden=true;$('prompt-picker').replaceChildren();$('prompt-picker').hidden=true;$('prompts-dialog').close();$('prompt-form').reset();$('prompt-id').value='';}};
}
