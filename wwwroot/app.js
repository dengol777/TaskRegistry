const $=id=>document.getElementById(id);
let current="manager",users=[],allTasks=[],notificationItems=[];
const ruDate=new Intl.DateTimeFormat("ru-RU",{day:"2-digit",month:"long",year:"numeric"});
function api(url,opts={}){
  const isForm=opts.body instanceof FormData;
  const headers={...(isForm?{}:{"Content-Type":"application/json"}),...(opts.headers||{})};
  return fetch(url+(url.includes("?")?"&":"?")+"user="+encodeURIComponent(current),{...opts,headers}).then(async response=>{
    if(!response.ok)throw Error((await response.text())||`Ошибка ${response.status}`);
    const type=response.headers.get("content-type")||"";return type.includes("application/json")?response.json():response.text();
  });
}
function safe(value){return String(value??"").replace(/[&<>"']/g,c=>({"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;","'":"&#39;"}[c]));}
function name(login){return users.find(u=>u.login===login)?.name||login;}
function date(value){if(!value)return "—";const s=String(value).slice(0,10).split("T")[0];const [y,m,d]=s.split("-").map(Number);return y&&m&&d?new Date(y,m-1,d).toLocaleDateString("ru-RU"):"—";}
function dayStart(value){const s=String(value||"").slice(0,10);const [y,m,d]=s.split("-").map(Number);return y&&m&&d?new Date(y,m-1,d).setHours(0,0,0,0):Infinity;}
function ownSubmitted(task,login=current){return (task.submitted||[]).includes(login);}
function ownAccepted(task,login=current){return (task.accepted||[]).includes(login);}
function ownReturned(task,login=current){return (task.returned||[]).includes(login);}
function isOverdue(task,login){return !ownSubmitted(task,login)&&!ownAccepted(task,login)&&dayStart((task.dueBy||{})[login]||task.due)<new Date().setHours(0,0,0,0);}
function isTaskDone(task){return current==="manager"?(task.assignees||[]).length>0&&task.assignees.every(login=>ownAccepted(task,login)):ownAccepted(task);}
function hasPendingReview(task){return current==="manager"?(task.assignees||[]).some(login=>ownSubmitted(task,login)&&!ownAccepted(task,login)):ownSubmitted(task)&&!ownAccepted(task);}
function pendingFor(task,login){return [...(task.extensions||[])].reverse().find(x=>x.by===login&&x.state==="Ожидает решения");}
function latestFor(task,login){return [...(task.extensions||[])].reverse().find(x=>x.by===login);}
function taskOverdue(task){return (task.assignees||[]).some(login=>isOverdue(task,login));}
function updateStats(tasks){const done=tasks.filter(t=>(t.assignees||[]).length>0&&t.assignees.every(login=>ownAccepted(t,login))).length;$ ("stat-total").textContent=tasks.length;$("stat-done").textContent=done;$("stat-active").textContent=tasks.length-done;$("stat-overdue").textContent=tasks.filter(t=>!((t.assignees||[]).length>0&&t.assignees.every(login=>ownAccepted(t,login)))&&taskOverdue(t)).length;$("record-count").textContent=`${tasks.length} ${tasks.length===1?"задача":tasks.length>=2&&tasks.length<=4?"задачи":"задач"}`;}
async function init(){
  try{
    users=await(await fetch("/api/users")).json();
    $("user").innerHTML=users.map(u=>`<option value="${safe(u.login)}">${safe(u.name)}</option>`).join("");
    $("user").value=current;
    $("user").onchange=()=>{current=$("user").value;$("notification-panel").hidden=true;$("notification-toggle").setAttribute("aria-expanded","false");draw();};
    $("notification-toggle").onclick=async()=>{
      const opening=$("notification-panel").hidden;
      $("notification-panel").hidden=!opening;
      $("notification-toggle").setAttribute("aria-expanded",String(opening));
      if(opening)await refreshNotifications();
    };
    $("mark-all-read").onclick=async()=>{try{await api("/api/notifications/read-all",{method:"POST"});await refreshNotifications();}catch(error){alert(error.message);}};
    $("notification-list").addEventListener("click",async e=>{
      const item=e.target.closest("button[data-notification-id]");if(!item)return;
      const notification=notificationItems.find(x=>x.id===item.dataset.notificationId);if(!notification)return;
      try{
        if(!notification.read)await api(`/api/notifications/${notification.id}/read`,{method:"POST"});
        $("notification-panel").hidden=true;$("notification-toggle").setAttribute("aria-expanded","false");
        $("search").value="";$("filter").value="all";if(current==="manager")$("assignee-filter").value="all";
        await draw();
        document.querySelector(`[data-task-id="${notification.taskId}"]`)?.scrollIntoView({behavior:"smooth",block:"center"});
        const target=document.querySelector(`[data-task-id="${notification.taskId}"]`);if(target){target.classList.add("notification-target");setTimeout(()=>target.classList.remove("notification-target"),1800);}
      }catch(error){alert(error.message);}
    });
    const specialistOptions=users.filter(u=>u.role==="specialist").map(u=>`<option value="${safe(u.login)}">${safe(u.name)}</option>`).join("");
    $("assignee-filter").innerHTML='<option value="all">Все специалисты</option>'+specialistOptions;
    function refreshAssigneeFields(){
      const selects=[...$("assignee-fields").querySelectorAll(".assignee-select")];
      const selected=selects.map(x=>x.value).filter(Boolean);
      selects.forEach(select=>{
        const currentValue=select.value;
        select.innerHTML='<option value="">Выберите исполнителя</option>'+users.filter(u=>u.role==="specialist").map(u=>`<option value="${safe(u.login)}" ${selected.includes(u.login)&&u.login!==currentValue?"disabled":""}>${safe(u.name)}</option>`).join("");
        select.value=currentValue;
      });
      $("add-assignee").disabled=selects.length>=users.filter(u=>u.role==="specialist").length;
    }
    $("assignee-fields").addEventListener("change",refreshAssigneeFields);
    $("add-assignee").onclick=()=>{
      const row=document.createElement("div");row.className="assignee-row";
      row.innerHTML='<select class="assignee-select" required aria-label="Дополнительный исполнитель"></select><button class="remove-assignee" type="button" aria-label="Удалить исполнителя" title="Удалить поле">×</button>';
      $("assignee-fields").append(row);refreshAssigneeFields();
    };
    $("assignee-fields").addEventListener("click",e=>{const remove=e.target.closest(".remove-assignee");if(remove){remove.closest(".assignee-row").remove();refreshAssigneeFields();}});
    refreshAssigneeFields();
    $("show-create").onclick=()=>{$("form").hidden=false;$("show-create").hidden=true;$("title").focus();};
    $("cancel-create").onclick=()=>{ $("form").hidden=true;$("show-create").hidden=false; };

    $("today").textContent=ruDate.format(new Date());
    $("create").onsubmit=async e=>{e.preventDefault();const button=e.submitter;button.disabled=true;try{await api("/api/tasks",{method:"POST",body:JSON.stringify({title:$("title").value,description:$("desc").value,due:$("due").value,assignees:[...$("assignee-fields").querySelectorAll(".assignee-select")].map(o=>o.value).filter(Boolean)})});e.target.reset();$("assignee-fields").innerHTML='<div class="assignee-row"><select class="assignee-select" required aria-label="Исполнитель"></select></div>';refreshAssigneeFields();$("form").hidden=true;$("show-create").hidden=false;$("filter").value="active";await draw();}catch(error){alert(error.message);}finally{button.disabled=false;}};
    ["search","filter","assignee-filter"].forEach(id=>$(id).addEventListener(id==="search"?"input":"change",renderTasks));
    await draw();
  }catch(error){$("tasks").innerHTML=`<div class="empty-state">Не удалось загрузить приложение: ${safe(error.message)}</div>`;}
}
async function refreshNotifications(){
  try{
    const result=await api("/api/notifications");notificationItems=result.items||[];
    const count=result.unread||0;$("notification-count").textContent=count>99?"99+":String(count);$("notification-count").hidden=count===0;
    $("mark-all-read").disabled=count===0;
    $("notification-list").innerHTML=notificationItems.length?notificationItems.map(item=>`<button type="button" class="notification-item ${item.read?"":"unread"}" data-notification-id="${item.id}"><span class="notification-item-top"><strong>${safe(item.title)}</strong><span>${new Date(item.created).toLocaleString("ru-RU")}</span></span><span class="notification-message">${safe(item.message)}</span><span class="notification-task">Открыть задачу №${item.taskNo}</span></button>`).join(""):'<div class="notification-empty">Новых уведомлений нет.</div>';
  }catch(error){$("notification-list").innerHTML=`<div class="notification-empty">Не удалось загрузить уведомления: ${safe(error.message)}</div>`;}
}
async function draw(){
  try{
    allTasks=await api("/api/tasks");
    const manager=current==="manager";
    if(!manager){$("form").hidden=true;$("show-create").hidden=true;}else if($("form").hidden){$("show-create").hidden=false;}
    $("assignee-filter-wrap").hidden=!manager;$("stats").hidden=!manager;
    $("welcome-title").textContent=manager?"Задачи службы ОТ":"Мои задачи";
    $("welcome-subtitle").textContent=manager?"Постановка поручений, проверка результатов и контроль исполнения":"Ваши поручения, индивидуальные сроки и результаты проверки";
    $("registry-title").textContent=manager?"Реестр задач":"Мои задачи";
    $("filter").querySelector('option[value="done"]').textContent=manager?"Завершённые (все приняты)":"Завершённые мной (приняты)";
    $("search").placeholder=manager?"Поиск по задачам и исполнителям":"Поиск по моим задачам";
    $("mail-panel").hidden=!manager;
    updateStats(allTasks);renderTasks();
    await refreshNotifications();
    if(manager)$("mail").textContent=await(await fetch("/api/mail")).text();
  }catch(error){$("tasks").innerHTML=`<div class="empty-state">Ошибка загрузки: ${safe(error.message)}</div>`;}
}
function renderTasks(){
  const manager=current==="manager",term=$("search").value.trim().toLocaleLowerCase("ru-RU"),filter=$("filter").value,assignee=$("assignee-filter").value;
  let tasks=allTasks.filter(task=>{
    const done=isTaskDone(task),review=hasPendingReview(task),overdue=!done&&!review&&taskOverdue(task);
    if(filter==="active"&&(done||review))return false;
    if(filter==="review"){
      // При выборе конкретного исполнителя проверяем статус именно его результата,
      // а не наличие любого исполнителя, ожидающего проверки.
      const reviewForSelected = manager && assignee !== "all"
        ? task.assignees.includes(assignee) && ownSubmitted(task, assignee) && !ownAccepted(task, assignee)
        : review;
      if(!reviewForSelected)return false;
    }
    if(filter==="done"&&!done)return false;if(filter==="overdue"&&!overdue)return false;
    if(manager&&assignee!=="all"&&!task.assignees.includes(assignee))return false;
    if(term){const hay=[task.title,task.description,...(manager?task.assignees.map(name):[])].join(" ").toLocaleLowerCase("ru-RU");if(!hay.includes(term))return false;}
    return true;
  });
  tasks.sort((a,b)=>{const aOver=manager&&taskOverdue(a)&&!isTaskDone(a),bOver=manager&&taskOverdue(b)&&!isTaskDone(b);return Number(bOver)-Number(aOver)||new Date(b.created)-new Date(a.created);});
  $("tasks").innerHTML=tasks.map(renderTask).join("")||`<div class="empty-state">${filter==="overdue"?"Просроченных задач нет.":filter==="done"?"Завершённых задач пока нет.":filter==="review"?"Работ на проверке нет.":"Задач по выбранным условиям не найдено."}</div>`;
}
function renderTask(task){
  const manager=current==="manager",done=isTaskDone(task),review=hasPendingReview(task),overdue=!done&&!review&&taskOverdue(task);
  const status=done?"Завершена":review?"На проверке у руководителя":overdue?"Есть просрочка":"В работе";
  const statusClass=done?"ok":review?"warn":overdue?"danger":"";
  const people=task.assignees.map(login=>{
    const ownDue=(task.dueBy||{})[login]||task.due,isSubmitted=ownSubmitted(task,login),isAccepted=ownAccepted(task,login),isReturned=ownReturned(task,login),pending=pendingFor(task,login),last=latestFor(task,login),late=isOverdue(task,login);
    const acknowledged=(task.acknowledged||[]).includes(login);
    let personState=isAccepted?"Принято руководителем":isSubmitted?"На проверке у руководителя":isReturned?"На доработке":!acknowledged?"Ожидает принятия":late?"Просрочено":"Принята к исполнению";
    let pillClass=isAccepted?"ok":isSubmitted?"wait":isReturned?"danger":!acknowledged?"wait":late?"overdue":"ok";
    let html=`<div class="person">`;
    if(manager)html+=`<div class="person-head"><strong>${safe(name(login))}</strong><span class="pill ${pillClass}">${personState}</span></div>`;
    else html+=`<div class="person-head"><strong>Мой результат</strong><span class="pill ${pillClass}">${personState}</span></div>`;
    html+=`<div class="person-meta">Индивидуальный срок: <b>${date(ownDue)}</b></div>`;
    if(last)html+=`<div class="request">Последний запрос: до <strong>${date(last.date)}</strong>. ${safe(last.reason||"Причина не указана")}<br>Решение: <strong>${safe(last.state)}</strong></div>`;
    const reviewNote=(task.reviewNotes||{})[login];
    if(reviewNote)html+=`<div class="request review-note"><strong>Замечания руководителя:</strong> ${safe(reviewNote)}</div>`;
    const submittedFiles=(task.submissionFiles||{})[login]||[];
    if(submittedFiles.length)html+=`<div class="request submitted-files"><strong>Приложенные результаты:</strong><ul>${submittedFiles.map(f=>`<li><a href="/api/tasks/${task.id}/files/${encodeURIComponent(login)}/${f.id}?user=${encodeURIComponent(current)}" target="_blank" rel="noopener">${safe(f.originalName)}</a> <span class="muted">(${(f.size/1024/1024).toFixed(2)} МБ)</span></li>`).join("")}</ul></div>`;
    if(manager&&pending)html+=`<div class="action"><button class="button primary" data-action="decision" data-id="${task.id}" data-login="${safe(login)}" data-approve="true">Согласовать продление</button><button class="button reject" data-action="decision" data-id="${task.id}" data-login="${safe(login)}" data-approve="false">Отклонить</button></div>`;
    if(manager&&isSubmitted)html+=`<div class="action review-actions"><button class="button primary" data-action="accept" data-id="${task.id}" data-login="${safe(login)}">Принять работу</button><button class="button reject" data-action="return" data-id="${task.id}" data-login="${safe(login)}">Вернуть на доработку</button></div>`;
    if(!manager&&!isAccepted&&!isSubmitted&&!acknowledged)
      html+=`<div class="action"><button class="button primary" data-action="acknowledge" data-id="${task.id}">Принять к исполнению</button></div>`;
    if(!manager&&!isAccepted&&!isSubmitted&&acknowledged){
      if(!pending)html+=`<div class="action"><input type="date" id="date-${task.id}" min="${String(ownDue).slice(0,10)}" aria-label="Новая дата продления"><input id="reason-${task.id}" placeholder="Причина продления" aria-label="Причина продления"><button class="button secondary" data-action="extend" data-id="${task.id}">Запросить продление</button></div>`;
      html+=`<div class="action submit-result"><input id="comment-${task.id}" placeholder="Комментарий о выполнении" aria-label="Комментарий о выполнении"><label class="file-pick">Прикрепить файлы<input id="files-${task.id}" type="file" multiple></label><button class="button primary" data-action="complete" data-id="${task.id}">${isReturned?"Повторно передать на проверку":"Передать на проверку руководителю"}</button></div>`;
    }
    html+="</div>";return html;
  }).join("");
  const overdueClass=overdue?"overdue-task":done?"completed-task":"";
  return `<article data-task-id="${task.id}" class="task ${overdueClass}"><div class="task-top"><div><h3><span class="task-number">№${task.no}</span>${safe(task.title)}</h3></div><span class="task-status ${statusClass}">${status}</span></div>${task.description?`<p class="task-description">${safe(task.description)}</p>`:""}<div class="people-title">${manager?"Исполнители и контроль результатов":"Мой срок и состояние выполнения"}</div><div class="people-grid">${people}</div><div class="task-footer"><button class="button secondary history-toggle" type="button" data-action="history" data-id="${task.id}" aria-expanded="false">История задачи</button><span class="muted">Создана: ${date(task.created)}</span></div><div class="history-panel" id="history-${task.id}" hidden></div></article>`;
}
$("tasks").addEventListener("click",async e=>{
  const button=e.target.closest("button[data-action]");if(!button)return;
  const {action,id,login,approve}=button.dataset;button.disabled=true;
  try{
    if(action==="history"){
      const panel=$(`history-${id}`);
      const opening=panel.hidden;
      panel.hidden=!opening;
      button.setAttribute("aria-expanded",String(opening));
      if(opening&&!panel.dataset.loaded){
        panel.innerHTML='<div class="history-loading">Загрузка истории…</div>';
        const result=await api(`/api/tasks/${id}/history`);
        const legacy=(result.legacy||[]).map(item=>`<div class="history-entry legacy-entry"><span class="history-time">Ранее</span><span>${safe(item)}</span></div>`).join("");
        const events=(result.events||[]).map(item=>`<div class="history-entry"><span class="history-time">${new Date(item.date).toLocaleString("ru-RU")}</span><span class="history-content"><strong>${safe(item.actorName)}</strong> — ${safe(item.description)}</span></div>`).join("");
        panel.innerHTML=legacy+events||'<div class="history-empty">Событий пока нет.</div>';
        panel.dataset.loaded="true";
      }
      return;
    }
    if(action==="acknowledge"){
      if(!confirm("Подтвердить, что вы ознакомились с задачей и принимаете её к исполнению?"))return;
      await api(`/api/tasks/${id}/acknowledge`,{method:"POST"});
    }
    if(action==="complete"){
      const form=new FormData();
      form.append("comment",$(`comment-${id}`).value);
      for(const file of $(`files-${id}`).files)form.append("files",file);
      await api(`/api/tasks/${id}/complete`,{method:"POST",body:form});
    }
    if(action==="extend"){const dateValue=$(`date-${id}`).value;if(!dateValue)throw Error("Укажите новую дату продления.");await api(`/api/tasks/${id}/extend`,{method:"POST",body:JSON.stringify({date:dateValue,reason:$(`reason-${id}`).value})});}
    if(action==="decision"){const ok=approve==="true";if(!confirm(`${ok?"Согласовать":"Отклонить"} продление срока для ${name(login)}?`))return;await api(`/api/tasks/${id}/decision/${encodeURIComponent(login)}`,{method:"POST",body:JSON.stringify({approve:ok})});}
    if(action==="accept"){if(!confirm(`Принять результат работы специалиста ${name(login)}?`))return;await api(`/api/tasks/${id}/accept/${encodeURIComponent(login)}`,{method:"POST"});}
    if(action==="return"){const comment=prompt(`Укажите замечания для специалиста ${name(login)}:`);if(comment===null)return;await api(`/api/tasks/${id}/return/${encodeURIComponent(login)}`,{method:"POST",body:JSON.stringify({comment})});}
    await draw();
  }catch(error){alert(error.message);}finally{button.disabled=false;}
});
init();
setInterval(()=>{if(!document.hidden)refreshNotifications();},30000);
