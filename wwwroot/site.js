'use strict';
const el=id=>document.getElementById(id);
const fmtAmount=n=>'₹'+Number(n).toLocaleString('en-IN',{maximumFractionDigits:2});
const escapeHtml=s=>String(s??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
let token='',user=null,lastResults=[],selected=null,hold=null,connection=null;
const authModal=()=>bootstrap.Modal.getOrCreateInstance(el('authModal'));
const bookingModal=()=>bootstrap.Modal.getOrCreateInstance(el('bookingModal'));
const paymentModal=()=>bootstrap.Modal.getOrCreateInstance(el('paymentModal'));
const today=()=>{const d=new Date();return [d.getFullYear(),String(d.getMonth()+1).padStart(2,'0'),String(d.getDate()).padStart(2,'0')].join('-')};
async function api(path,opts={}){
 const method=opts.method??'GET',headers={'Accept':'application/json',...(opts.body?{'Content-Type':'application/json'}:{}),...(method!=='GET'?{'RequestVerificationToken':token}:{}),...opts.headers};
 const response=await fetch('/api'+path,{...opts,method,headers,credentials:'same-origin'});
 let body;try{body=await response.json()}catch{body={message:'Unexpected server response.'}}
 if(!response.ok)throw new Error(body.message??`Request failed (${response.status})`);
 return body;
}
function flash(msg,type='danger'){el('alert').innerHTML=`<div class="alert alert-${type} alert-dismissible fade show">${escapeHtml(msg)}<button class="btn-close" data-bs-dismiss="alert" aria-label="Close"></button></div>`;window.scrollTo({top:190,behavior:'smooth'});}
async function loadCsrf(){token=(await api('/csrf')).token;}
async function session(){try{user=await api('/me')}catch{user=null}el('identity').textContent=user?user.name:'';el('authButton').textContent=user?'Sign out':'Sign in';await bookings();}
async function stations(){const data=await api('/stations');for(const id of ['from','to'])el(id).innerHTML='<option value="">Choose station</option>'+data.map(x=>`<option value="${x.id}">${escapeHtml(x.name)} (${escapeHtml(x.code)})</option>`).join('');el('from').value='1';el('to').value='3';}
async function search(){const from=el('from').value,to=el('to').value,date=el('date').value;if(!from||!to||!date)return;
 el('searchButton').disabled=true;try{lastResults=await api(`/search?from=${encodeURIComponent(from)}&to=${encodeURIComponent(to)}&date=${encodeURIComponent(date)}`);renderResults();await subscribe(lastResults,date);}catch(e){flash(e.message)}finally{el('searchButton').disabled=false}}
function renderResults(){const byService=lastResults.reduce((acc,x)=>{(acc[x.serviceId]??=[]).push(x);return acc;},{});el('resultCount').textContent=`${Object.keys(byService).length} train(s) found`;
 el('results').innerHTML=Object.values(byService).length?Object.values(byService).map(rows=>{
 const r=rows[0];return `<article class="card border-0 shadow-sm train-card p-4"><div class="d-flex justify-content-between align-items-start flex-wrap gap-2"><div><span class="small text-secondary">${escapeHtml(r.number)}</span><h3 class="h5 fw-bold">${escapeHtml(r.name)}</h3><div class="small text-secondary">${escapeHtml(r.fromCode)} → ${escapeHtml(r.toCode)} · ${escapeHtml(r.departure)} departure · ${escapeHtml(r.arrival)} arrival</div></div><span class="badge text-bg-light">Daily service · demo</span></div><div class="d-flex flex-wrap gap-2 mt-3">${rows.map(x=>`<button class="class-pill" data-service="${x.serviceId}" data-class="${escapeHtml(x.travelClass)}" ${x.available===0?'disabled':''} aria-label="Book ${escapeHtml(x.travelClass)} class, ${x.available} seats available"><b>${escapeHtml(x.travelClass)}</b><div class="small text-success">${x.available} available</div><div class="fw-semibold mt-1">${fmtAmount(x.fare)}</div></button>`).join('')}</div></article>`}).join(''):'<div class="empty">No direct services found for this route.</div>';
 el('results').querySelectorAll('[data-service]').forEach(btn=>btn.addEventListener('click',()=>choose(Number(btn.dataset.service),btn.dataset.class)));
}
function choose(service,travelClass){if(!user){flash('Please sign in to reserve tickets.','warning');authModal().show();return}selected=lastResults.find(x=>x.serviceId===service&&x.travelClass===travelClass);
 el('bookingTitle').textContent=selected.name+' · '+travelClass;el('bookingInfo').textContent=`${selected.fromCode} → ${selected.toCode} · ${el('date').value}`;
 el('passengerCount').value='1';passengerFields();bookingModal().show();}
function passengerFields(){const count=Number(el('passengerCount').value);el('totalFare').textContent=fmtAmount((selected?.fare??0)*count);
 el('passengerFields').innerHTML=Array.from({length:count},(_,i)=>`<div class="row g-2 mb-3"><div class="col-12"><b class="small">Passenger ${i+1}</b></div><div class="col-md-6"><label for="name${i}" class="form-label small">Full name</label><input id="name${i}" class="form-control" maxlength="120" required></div><div class="col-3"><label for="age${i}" class="form-label small">Age</label><input id="age${i}" type="number" min="1" max="120" class="form-control" required></div><div class="col-3"><label for="gender${i}" class="form-label small">Gender</label><select id="gender${i}" class="form-select"><option value="M">Male</option><option value="F">Female</option><option value="X">Other</option></select></div></div>`).join('');}
async function reserve(ev){ev.preventDefault();const btn=el('reserveButton');btn.disabled=true;try{
 const passengers=Array.from({length:Number(el('passengerCount').value)},(_,i)=>({fullName:el('name'+i).value,age:Number(el('age'+i).value),gender:el('gender'+i).value}));
 // A new key for a new user action. Reuse the same key when retrying an uncertain request.
 const idempotencyKey=window.pendingKey??crypto.randomUUID();window.pendingKey=idempotencyKey;
 const payload={serviceId:selected.serviceId,travelDate:el('date').value,fromStop:selected.fromStop,toStop:selected.toStop,travelClass:selected.travelClass,passengers,idempotencyKey};
 hold=await api('/bookings/hold',{method:'POST',body:JSON.stringify(payload)});window.pendingKey=null;
 bookingModal().hide();el('paymentDetails').innerHTML=`<p class="mb-1">Booking reference <b>${escapeHtml(hold.reference)}</b></p><p class="mb-1">Amount <b>${fmtAmount(hold.total)}</b></p><p class="small text-secondary">Hold expires at ${new Date(hold.holdExpiresUtc).toLocaleTimeString()}</p>`;
 paymentModal().show();await search();await bookings();
 }catch(e){flash(e.message)}finally{btn.disabled=false}}
async function pay(){el('confirmPay').disabled=true;try{const b=await api(`/bookings/${hold.id}/pay-demo`,{method:'POST',body:JSON.stringify({simulateSuccess:true})});paymentModal().hide();flash(`Demo booking ${b.reference} confirmed!`, 'success');await bookings();await search();}catch(e){flash(e.message)}finally{el('confirmPay').disabled=false}}
async function bookings(){if(!user){el('bookings').textContent='Sign in to view your booking history.';return}try{const items=await api('/bookings');el('bookings').innerHTML=items.length?items.map(b=>`<div class="ticket"><div class="d-flex justify-content-between gap-2"><strong>${escapeHtml(b.reference)}</strong><span class="status ${b.status.toLowerCase()}">${escapeHtml(b.status)}</span></div><div class="small">${escapeHtml(b.trainName)} · ${escapeHtml(b.fromStation)} → ${escapeHtml(b.toStation)}</div><div class="small text-secondary">${escapeHtml(b.travelDate)} · ${fmtAmount(b.total)}</div>${b.status==='Held'?`<button class="btn btn-sm btn-outline-primary mt-2" data-pay="${b.id}">Complete demo payment</button>`:''}</div>`).join(''):'No bookings yet.';
 el('bookings').querySelectorAll('[data-pay]').forEach(b=>b.onclick=async()=>{hold=await api('/bookings/'+b.dataset.pay);el('paymentDetails').textContent=`Booking ${hold.reference} · ${fmtAmount(hold.total)}`;paymentModal().show()});}catch(e){el('bookings').textContent=e.message}}
async function subscribe(results,date){if(!connection)return;for(const id of new Set(results.map(x=>x.serviceId))){try{await connection.invoke('Subscribe',id,date)}catch{}}}
async function live(){if(typeof signalR==='undefined')return;connection=new signalR.HubConnectionBuilder().withUrl('/hubs/rail').withAutomaticReconnect().build();
 connection.on('inventoryChanged',async()=>{if(el('from').value&&el('to').value)await search()});connection.onreconnected(()=>subscribe(lastResults,el('date').value));try{await connection.start()}catch{connection=null}}
async function start(){el('date').value=today();el('date').min=today();const max=new Date();max.setDate(max.getDate()+120);el('date').max=max.toISOString().slice(0,10);
 el('searchForm').onsubmit=e=>{e.preventDefault();search()};el('passengerCount').onchange=passengerFields;el('bookingForm').onsubmit=reserve;el('confirmPay').onclick=pay;el('refreshBookings').onclick=bookings;
 el('authButton').onclick=async()=>{if(user){try{await api('/logout',{method:'POST',body:'{}'});await session();flash('Signed out.','info')}catch(e){flash(e.message)}}else authModal().show()};
 let register=false;for(const [id,state] of [['loginTab',false],['registerTab',true]])el(id).onclick=()=>{register=state;el('nameGroup').classList.toggle('d-none',!state);el('fullName').required=state;el('password').autocomplete=state?'new-password':'current-password';el('authSubmit').textContent=state?'Create account':'Sign in';el('loginTab').classList.toggle('active',!state);el('registerTab').classList.toggle('active',state)};
 el('authForm').onsubmit=async e=>{e.preventDefault();try{const payload={email:el('email').value,password:el('password').value,...(register?{fullName:el('fullName').value}:{})};await api(register?'/register':'/login',{method:'POST',body:JSON.stringify(payload)});authModal().hide();el('authForm').reset();await session();flash('Account ready. You can now reserve seats.','success')}catch(err){flash(err.message)}};
 try{await loadCsrf();await stations();await session();await live();await search()}catch(e){flash('Could not initialize: '+e.message)}
}
document.addEventListener('DOMContentLoaded',start);
