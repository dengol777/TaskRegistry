const $=id=>document.getElementById(id);
let current="",currentRole="",users=[],allTasks=[],notificationItems=[],templates=[],managerTab="registry",editingTemplateId=null,editingTaskId=null,calendarViewDate=new Date();
const selectedFilesByTask=new Map();
const ruDate=new Intl.DateTimeFormat("ru-RU",{day:"2-digit",month:"long",year:"numeric"});
const taskCategories=["Организация охраны труда","Обучение и инструктажи","Медицинские осмотры","Средства индивидуальной защиты","Специальная оценка условий труда","Производственный контроль и проверки","Расследование происшествий","Документация и отчётность","Прочее"];
const taskPriorities=["Низкий","Обычный","Высокий","Критический"];
const categoryOptions=items=>items.map(x=>`<option value="${safe(x)}">${safe(x)}</option>`).join("");
function refreshAssigneeFields(){
  const selects=[...$("assignee-fields").querySelectorAll(".assignee-select")];
  const selected=selects.map(x=>x.value).filter(Boolean);
  selects.forEach(select=>{
    const currentValue=select.value;
    select.innerHTML='<option value="">Выберите исполнителя</option>'+users.filter(u=>u.role==="specialist").map(u=>'<option value="'+safe(u.login)+'" '+(selected.includes(u.login)&&u.login!==currentValue?"disabled":"")+'>'+safe(u.name)+'</option>').join("");
    select.value=currentValue;
  });
  $("add-assignee").disabled=selects.length>=users.filter(u=>u.role==="specialist").length;
}
function setAssigneeValues(values=[]){
  const selected=[...new Set(values)].filter(login=>users.some(u=>u.login===login&&u.role==="specialist"));
  const rows=selected.length?selected:[""];
  $("assignee-fields").innerHTML=rows.map((login,index)=>'<div class="assignee-row"><select class="assignee-select" required aria-label="Исполнитель '+(index+1)+'"></select>'+(index?'<button class="remove-assignee" type="button" aria-label="Удалить исполнителя" title="Удалить поле">×</button>':"")+"</div>").join("");
  const selects=[...$("assignee-fields").querySelectorAll(".assignee-select")];
  selects.forEach((select,index)=>{
    const currentValue=rows[index];
    select.innerHTML='<option value="">Выберите исполнителя</option>'+users.filter(u=>u.role==="specialist").map(u=>'<option value="'+safe(u.login)+'" '+(selected.includes(u.login)&&u.login!==currentValue?"disabled":"")+'>'+safe(u.name)+'</option>').join("");
    select.value=currentValue;
  });
  refreshAssigneeFields();
}
function localIsoDate(value){const d=value instanceof Date?value:new Date(value);return d.getFullYear()+"-"+String(d.getMonth()+1).padStart(2,"0")+"-"+String(d.getDate()).padStart(2,"0");}
function openTaskEditor(task){
  if(currentRole!=="manager"||task.isCancelled||isTaskDone(task))return;
  editingTaskId=task.id;
  $("form").hidden=false;$("show-create").hidden=true;
  $("create-heading").textContent="Редактировать задачу №"+task.no;
  $("create").querySelector('button[type="submit"]').textContent="Сохранить изменения";
  $("title").value=task.title||"";$("desc").value=task.description||"";
  $("category").value=task.category||"Прочее";$("priority").value=task.priority||"Обычный";
  $("due").value=String(task.due||"").slice(0,10);
  setAssigneeValues(task.assignees||[]);
  $("edit-due-fields").innerHTML=(task.assignees||[]).map(login=>{
    const due=(task.dueBy||{})[login]||task.due;
    return '<label class="field edit-due-item">'+safe(name(login))+'<input type="date" data-edit-due="'+safe(login)+'" value="'+String(due||"").slice(0,10)+'" required></label>';
  }).join("");
  $("edit-due-fields").hidden=false;
  $("form").scrollIntoView({behavior:"smooth",block:"start"});$("title").focus();
}
function resetTaskEditor(){
  editingTaskId=null;$("edit-due-fields").hidden=true;$("edit-due-fields").innerHTML="";
  $("create-heading").textContent="Поставить задачу";
  $("create").querySelector('button[type="submit"]').textContent="Создать задачу";
}
function renderTemplateAssignees(selected=[]){
  $("template-assignees").innerHTML=users.filter(u=>u.role==="specialist").map(u=>'<label class="template-assignee"><input type="checkbox" value="'+safe(u.login)+'" '+(selected.includes(u.login)?"checked":"")+'><span>'+safe(u.name)+'</span></label>').join("");
}
function selectedTemplateAssignees(){return [...$("template-assignees").querySelectorAll('input[type="checkbox"]:checked')].map(x=>x.value);}
function syncRepeatControls(){
  const enabled=$("template-repeat-enabled").checked,mode=$("template-repeat-mode").value;
  $("template-repeat-settings").hidden=!enabled;
  $("template-repeat-start").required=enabled;
  $("template-frequency-wrap").hidden=mode==="interval";
  $("template-interval-wrap").hidden=mode!=="interval";
  $("template-interval-days").required=enabled&&mode==="interval";
}
function openTemplateEditor(template=null,fromTaskForm=false){
  editingTemplateId=template?.id||null;
  const dueValue=$("due").value;let dueDays=template?.dueDays||7;
  if(fromTaskForm&&dueValue){const today=new Date();today.setHours(0,0,0,0);const due=new Date(dueValue+"T00:00:00");dueDays=Math.max(1,Math.min(3650,Math.ceil((due-today)/86400000)));}
  $("template-name").value=template?.name||(fromTaskForm?$("title").value.trim():"");
  $("template-title").value=template?.title||(fromTaskForm?$("title").value:"");
  $("template-description").value=template?.description||(fromTaskForm?$("desc").value:"");
  $("template-category").value=template?.category||(fromTaskForm?$("category").value:"Прочее");
  $("template-priority").value=template?.priority||(fromTaskForm?$("priority").value:"Обычный");
  $("template-days").value=dueDays;
  $("template-repeat-enabled").checked=!!template?.repeatEnabled;
  $("template-repeat-mode").value=template?.repeatMode||"calendar";
  $("template-repeat-frequency").value=template?.repeatFrequency||"monthly";
  $("template-repeat-start").value=localIsoDate(template?.repeatStart||new Date());
  $("template-interval-days").value=template?.intervalDays||30;
  $("template-repeat-end").value=template?.repeatEndDate?localIsoDate(template.repeatEndDate):"";
  $("template-max-occurrences").value=template?.maxOccurrences||0;
  syncRepeatControls();
  const assignees=template?.assignees||(fromTaskForm?[...$("assignee-fields").querySelectorAll(".assignee-select")].map(x=>x.value).filter(Boolean):[]);
  renderTemplateAssignees(assignees);
  $("template-editor-title").textContent=template?"Изменить шаблон":"Новый шаблон";
  $("template-save").textContent=template?"Сохранить изменения":"Сохранить шаблон";
  $("template-form").hidden=false;$("template-name").focus();
}
async function loadTemplates(){
  try{
    templates=await api("/api/templates");
    $("templates-list").innerHTML=templates.length?templates.map(t=>{
      const assigned=(t.assignees||[]).map(name).join(", ");
      const terminal=t.repeatStopped||t.repeatCompleted;
      const repeatLabel=t.repeatStopped?"Расписание остановлено":t.repeatCompleted?"Расписание завершено":t.repeatPaused?"Повторение приостановлено":"Повторение включено";
      const repeatInfo=t.repeatEnabled?'<div class="template-repeat-status '+(terminal?"muted":"")+'"><strong>'+repeatLabel+'</strong><span>Следующее создание: '+(t.nextRun?date(t.nextRun):"не назначено")+'</span><span>Создано: '+(t.occurrencesCreated||0)+(t.maxOccurrences>0?" из "+t.maxOccurrences:"")+'</span>'+(t.repeatEndDate?'<span>До: '+date(t.repeatEndDate)+'</span>':"")+'</div>':'<div class="template-repeat-status muted">Автоматическое повторение выключено</div>';
      const history=(t.recurrenceHistory||[]).slice().reverse();
      const historyHtml=history.length?'<details class="template-recurrence-history"><summary>История повторений ('+history.length+')</summary><ul>'+history.map(h=>'<li><span>'+date(h.scheduledFor)+' · '+(h.processedAt?new Date(h.processedAt).toLocaleString("ru-RU"):"")+'</span><span>'+(h.action==="created"?"Создана задача №"+(h.taskNo||""):h.action==="skipped"?"Пропущено":h.action==="stopped"?"Остановлено":"Событие")+'</span></li>').join("")+'</ul></details>':"";
      const active=t.repeatEnabled&&!terminal;
      return '<article class="template-card" data-template-id="'+t.id+'"><h3>'+safe(t.name)+'</h3><div class="template-card-description"><strong>'+safe(t.title)+'</strong>'+(t.description?"\n"+safe(t.description):"")+'</div><div class="template-card-meta"><span>'+safe(t.category)+'</span><span>'+safe(t.priority)+' приоритет</span><span>'+t.dueDays+' дн.</span></div><div class="template-card-assignees">'+(assigned?"Исполнители по умолчанию: "+safe(assigned):"Исполнители не заданы")+'</div>'+repeatInfo+historyHtml+'<div class="template-card-actions"><button class="button primary" type="button" data-template-action="use" data-id="'+t.id+'">＋ Создать задачу</button><button class="button secondary" type="button" data-template-action="edit" data-id="'+t.id+'">Изменить</button>'+(active?'<button class="button secondary" type="button" data-template-action="toggle" data-id="'+t.id+'">'+(t.repeatPaused?"Возобновить":"Приостановить")+'</button>'+(t.repeatPaused?"":'<button class="button secondary" type="button" data-template-action="skip" data-id="'+t.id+'">Пропустить ближайшую</button>')+'<button class="button reject" type="button" data-template-action="stop" data-id="'+t.id+'">Остановить навсегда</button>':"")+'<button class="button reject" type="button" data-template-action="delete" data-id="'+t.id+'">Удалить</button></div></article>';
    }).join(""):'<div class="empty-state">Шаблонов пока нет. Создайте первый шаблон или сохраните заполненную форму задачи.</div>';
  }catch(error){$("templates-list").innerHTML='<div class="empty-state">Не удалось загрузить шаблоны: '+safe(error.message)+'</div>';}
}
async function loadUsers(){
  try{
    users=await api("/api/users");
    const specialists=users.filter(u=>u.role==="specialist");
    $("users-count").textContent="Специалистов: "+specialists.length;
    $("users-list").innerHTML=specialists.length?specialists.map(u=>
      '<article class="user-card">'+
        '<div class="user-card-info">'+
          '<strong>'+safe(u.name||"ФИО не указано")+'</strong>'+
          '<span>Логин: '+safe(u.login)+'</span>'+
          '<span>Электронная почта: '+safe(u.email||"—")+'</span>'+
          '<span>Предприятие: '+safe(u.enterprise||"—")+'</span>'+
          '<span>Должность: '+safe(u.position||"—")+'</span>'+
        '</div>'+
        '<span class="user-status '+(u.isActive?"active":"inactive")+'">'+(u.isActive?"Активна":"Заблокирована")+'</span>'+
        '<button class="button secondary user-edit-button" type="button" data-user-action="edit" data-login="'+safe(u.login)+'">Редактировать</button>'+
      '</article>'
    ).join(""):'<div class="empty-state">Специалисты ещё не добавлены. Создайте первую учётную запись.</div>';

    const options=specialists.filter(u=>u.isActive).map(u=>'<option value="'+safe(u.login)+'">'+safe(u.name)+'</option>').join("");
    $("assignee-filter").innerHTML='<option value="all">Все специалисты</option>'+options;
    $("analytics-assignee").innerHTML='<option value="all">Все специалисты</option>'+options;
    $("calendar-assignee").innerHTML='<option value="all">Все специалисты</option>'+options;
    refreshAssigneeFields();
  }catch(error){
    $("users-list").innerHTML='<div class="empty-state">Не удалось загрузить пользователей: '+safe(error.message)+'</div>';
  }
}function openUserEditor(login){
  const user=users.find(u=>u.login===login&&u.role==="specialist");
  if(!user)return;
  $("user-edit-form").reset();
  $("edit-user-login").value=user.login;
  $("edit-user-surname").value=user.surname||"";
  $("edit-user-firstname").value=user.firstName||"";
  $("edit-user-patronymic").value=user.patronymic||"";
  $("edit-user-email").value=user.email||"";
  $("edit-user-enterprise").value=user.enterprise||"";
  $("edit-user-position").value=user.position||"";
  $("edit-user-password").value="";
  $("edit-user-active").checked=!!user.isActive;
  $("user-edit-message").hidden=true;
  $("user-edit-form").hidden=false;
  $("user-edit-form").scrollIntoView({behavior:"smooth",block:"start"});
  $("edit-user-surname").focus();
}
function closeUserEditor(){
  $("user-edit-form").hidden=true;
  $("user-edit-form").reset();
}async function createSpecialist(event){
  event.preventDefault();
  const button=$("user-create-form").querySelector('button[type="submit"]');
  const message=$("user-form-message");
  button.disabled=true;
  message.hidden=true;
  const payload={
    surname:$("new-user-surname").value.trim(),
    firstName:$("new-user-firstname").value.trim(),
    patronymic:$("new-user-patronymic").value.trim(),
    email:$("new-user-email").value.trim(),
    enterprise:$("new-user-enterprise").value.trim(),
    position:$("new-user-position").value.trim(),
    password:$("new-user-password").value
  };
  try{
    await api("/api/users",{method:"POST",body:JSON.stringify(payload)});
    $("user-create-form").reset();
    message.textContent="Учётная запись специалиста успешно создана.";
    message.hidden=false;
    await loadUsers();
  }catch(error){
    message.textContent="Не удалось создать учётную запись: "+error.message;
    message.hidden=false;
  }finally{
    button.disabled=false;
  }
}function applyTaskTemplate(template){
  managerTab="registry";applyManagerTab();$("form").hidden=false;$("show-create").hidden=true;
  $("title").value=template.title||"";$("desc").value=template.description||"";$("category").value=template.category||"Прочее";$("priority").value=template.priority||"Обычный";
  const due=new Date();due.setHours(0,0,0,0);due.setDate(due.getDate()+Math.max(1,Number(template.dueDays)||7));$("due").value=localIsoDate(due);
  setAssigneeValues(template.assignees||[]);$("title").focus();
}
let csrfToken="";

async function refreshCsrfToken(){
  const response=await fetch("/api/auth/csrf",{credentials:"same-origin",cache:"no-store"});
  if(!response.ok)throw Error("Не удалось получить защитный токен.");
  const data=await response.json();
  if(!data.token)throw Error("Сервер не выдал защитный токен.");
  csrfToken=data.token;
}

function api(url,opts={}){
  const method=(opts.method||"GET").toUpperCase();
  const isUnsafe=!["GET","HEAD","OPTIONS","TRACE"].includes(method);
  if(isUnsafe&&!csrfToken)throw Error("Защитный токен не получен. Обновите страницу.");
  const isForm=opts.body instanceof FormData;
  const headers={...(isForm?{}:{"Content-Type":"application/json"}),...(opts.headers||{})};
  if(isUnsafe)headers["X-CSRF-TOKEN"]=csrfToken;
  return fetch(url,{...opts,headers,credentials:"same-origin"}).then(async response=>{
    if(!response.ok)throw Error((await response.text())||`Ошибка ${response.status}`);
    const type=response.headers.get("content-type")||"";return type.includes("application/json")?response.json():response.text();
  });
}function safe(value){return String(value??"").replace(/[&<>"']/g,c=>({"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;","'":"&#39;"}[c]));}
function name(login){return users.find(u=>u.login===login)?.name||login;}
function date(value){if(!value)return "—";const s=String(value).slice(0,10).split("T")[0];const [y,m,d]=s.split("-").map(Number);return y&&m&&d?new Date(y,m-1,d).toLocaleDateString("ru-RU"):"—";}
function dayStart(value){const s=String(value||"").slice(0,10);const [y,m,d]=s.split("-").map(Number);return y&&m&&d?new Date(y,m-1,d).setHours(0,0,0,0):Infinity;}
function ownSubmitted(task,login=current){return (task.submitted||[]).includes(login);}
function ownAccepted(task,login=current){return (task.accepted||[]).includes(login);}
function ownReturned(task,login=current){return (task.returned||[]).includes(login);}
function isOverdue(task,login){return !ownSubmitted(task,login)&&!ownAccepted(task,login)&&dayStart((task.dueBy||{})[login]||task.due)<new Date().setHours(0,0,0,0);}
function isTaskDone(task){return currentRole==="manager"?(task.assignees||[]).length>0&&task.assignees.every(login=>ownAccepted(task,login)):ownAccepted(task);}
function hasPendingReview(task){return currentRole==="manager"?(task.assignees||[]).some(login=>ownSubmitted(task,login)&&!ownAccepted(task,login)):ownSubmitted(task)&&!ownAccepted(task);}
function pendingFor(task,login){return [...(task.extensions||[])].reverse().find(x=>x.by===login&&x.state==="Ожидает решения");}
function latestFor(task,login){return [...(task.extensions||[])].reverse().find(x=>x.by===login);}
function taskOverdue(task){return (task.assignees||[]).some(login=>isOverdue(task,login));}
function updateStats(tasks){tasks=tasks.filter(t=>!t.isCancelled);const done=tasks.filter(isTaskDone).length;const review=tasks.filter(t=>!isTaskDone(t)&&hasPendingReview(t)).length;const overdue=tasks.filter(t=>!isTaskDone(t)&&!hasPendingReview(t)&&taskOverdue(t)).length;const active=tasks.length-done-review-overdue;$("stat-total").textContent=tasks.length;$("stat-active").textContent=active;$("stat-review").textContent=review;$("stat-overdue").textContent=overdue;$("stat-done").textContent=done;$("record-count").textContent=`${tasks.length} ${tasks.length===1?"задача":tasks.length>=2&&tasks.length<=4?"задачи":"задач"}`;}
async function openProfile(){
  try{
    const profile=await api("/api/profile");
    $("profile-login").value=profile.login||"";
    $("profile-surname").value=profile.surname||"";
    $("profile-firstname").value=profile.firstName||"";
    $("profile-patronymic").value=profile.patronymic||"";
    $("profile-email").value=profile.email||"";
    $("profile-enterprise").value=profile.enterprise||"";
    $("profile-position").value=profile.position||"";
    $("profile-form-message").hidden=true;
    $("profile-password-message").hidden=true;
    $("profile-password-form").reset();
    $("registry-panel").hidden=true;
    $("analytics-panel").hidden=true;
    $("templates-panel").hidden=true;
    $("users-panel").hidden=true;
    $("calendar-panel").hidden=true;
    $("profile-panel").hidden=false;
    $("mail-panel").hidden=true;
    $("profile-surname").focus();
  }catch(error){
    alert("Не удалось открыть профиль: "+error.message);
  }
}
function closeProfile(){
  $("profile-panel").hidden=true;
  $("mail-panel").hidden=false;
  applyManagerTab();
}async function enterApp(){
  const me=await api("/api/auth/me");
  current=me.login;
  currentRole=me.role;
  users=me.role==="manager"?await api("/api/users"):[me];
  $("current-user-name").textContent=me.name+(me.role==="manager"?" · Руководитель":" · Специалист");
  $("login-screen").hidden=true;
  $("app-shell").hidden=false;
  $("topbar-actions").hidden=false;
  await init();
}

async function bootAuth(){

  const loginForm=$("login-form");
  const setupForm=$("setup-form");
  const errorBox=$("auth-error");

  function showError(error){
    errorBox.textContent=error.message||"Не удалось выполнить запрос.";
    errorBox.hidden=false;
  }

  loginForm.addEventListener("submit",async event=>{
    event.preventDefault();
    errorBox.hidden=true;
    const button=loginForm.querySelector('button[type="submit"]');
    button.disabled=true;
    try{
    await refreshCsrfToken();
      await api("/api/auth/login",{method:"POST",body:JSON.stringify({
        login:$("login-name").value,
        password:$("login-password").value
      })});
      await refreshCsrfToken();
      loginForm.reset();
      await enterApp();
    }catch(error){showError(error);}
    finally{button.disabled=false;}
  });

  setupForm.addEventListener("submit",async event=>{
    event.preventDefault();
    errorBox.hidden=true;
    const button=setupForm.querySelector('button[type="submit"]');
    button.disabled=true;
    try{
      await api("/api/auth/setup",{method:"POST",body:JSON.stringify({
        setupToken:$("setup-token").value,
        name:$("setup-name").value,
        email:$("setup-email").value,
        password:$("setup-password").value
      })});
      await refreshCsrfToken();
      setupForm.reset();
      await enterApp();
    }catch(error){showError(error);}
    finally{button.disabled=false;}
  });

  $("current-user-name").addEventListener("click",openProfile);
  $("profile-back").addEventListener("click",closeProfile);

  $("profile-form").addEventListener("submit",async event=>{
    event.preventDefault();
    const button=$("profile-form").querySelector('button[type="submit"]');
    const message=$("profile-form-message");
    const payload={
      surname:$("profile-surname").value.trim(),
      firstName:$("profile-firstname").value.trim(),
      patronymic:$("profile-patronymic").value.trim(),
      email:$("profile-email").value.trim(),
      enterprise:$("profile-enterprise").value.trim(),
      position:$("profile-position").value.trim()
    };
    button.disabled=true;
    message.hidden=true;
    try{
      const updated=await api("/api/profile",{method:"PUT",body:JSON.stringify(payload)});
      const fullName=[payload.surname,payload.firstName,payload.patronymic].filter(Boolean).join(" ");
      $("current-user-name").textContent=fullName;
      if(currentRole==="manager"){
        await loadUsers();
      }else{
        users=[{...users[0],...updated,name:fullName,...payload}];
      }
      message.textContent="Личные данные успешно сохранены.";
      message.hidden=false;
    }catch(error){
      message.textContent="Не удалось сохранить данные: "+error.message;
      message.hidden=false;
    }finally{
      button.disabled=false;
    }
  });

  $("profile-password-form").addEventListener("submit",async event=>{
    event.preventDefault();
    const button=$("profile-password-form").querySelector('button[type="submit"]');
    const message=$("profile-password-message");
    button.disabled=true;
    message.hidden=true;
    try{
      await api("/api/profile/change-password",{method:"POST",body:JSON.stringify({
        currentPassword:$("profile-current-password").value,
        newPassword:$("profile-new-password").value,
        confirmPassword:$("profile-confirm-password").value
      })});
      $("profile-password-form").reset();
      message.textContent="Пароль успешно изменён.";
      message.hidden=false;
    }catch(error){
      message.textContent="Не удалось изменить пароль: "+error.message;
      message.hidden=false;
    }finally{
      button.disabled=false;
    }
  });
  $("logout-button").addEventListener("click",async()=>{
    try{
      await api("/api/auth/logout",{method:"POST"});
      await refreshCsrfToken();
      current="";
      currentRole="";
      users=[];
      $("app-shell").hidden=true;
      $("topbar-actions").hidden=true;
      $("login-screen").hidden=false;
      $("auth-title").textContent="Вход в систему";
      $("auth-description").textContent="Введите логин и пароль для продолжения работы.";
      loginForm.hidden=false;
      setupForm.hidden=true;
      errorBox.hidden=true;
    }catch(error){showError(error);}
  });

  try{
    await refreshCsrfToken();
    const status=await api("/api/auth/status");
    if(status.setupRequired){
      $("auth-title").textContent="Первичная настройка";
      $("auth-description").textContent="Создайте первую учётную запись руководителя службы ОТ.";
      loginForm.hidden=true;
      setupForm.hidden=false;
      return;
    }
    loginForm.hidden=false;
    setupForm.hidden=true;
    try{
      await enterApp();
    }catch(error){
      if(!error.message.includes("401"))showError(error);
    }
  }catch(error){
    loginForm.hidden=false;
    setupForm.hidden=true;
    showError(error);
  }
}
async function init(){
  try{
    $("home-link").onclick=()=>{
      managerTab="registry";
      $("form").hidden=true;resetTaskEditor();
      $("show-create").hidden=currentRole!=="manager";
      $("template-quick-panel").hidden=true;
      $("template-form").hidden=true;
      editingTemplateId=null;
      $("notification-panel").hidden=true;
      $("notification-toggle").setAttribute("aria-expanded","false");
      applyManagerTab();
      window.scrollTo({top:0,behavior:"smooth"});
    };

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
        if(currentRole==="manager")managerTab="registry";
        $("notification-panel").hidden=true;$("notification-toggle").setAttribute("aria-expanded","false");
        $("search").value="";$("filter").value="all";if(currentRole==="manager")$("assignee-filter").value="all";
        await draw();
        document.querySelector(`[data-task-id="${notification.taskId}"]`)?.scrollIntoView({behavior:"smooth",block:"center"});
        const target=document.querySelector(`[data-task-id="${notification.taskId}"]`);if(target){target.classList.add("notification-target");setTimeout(()=>target.classList.remove("notification-target"),1800);}
      }catch(error){alert(error.message);}
    });
    const specialistOptions=users.filter(u=>u.role==="specialist").map(u=>`<option value="${safe(u.login)}">${safe(u.name)}</option>`).join("");
    $("assignee-filter").innerHTML='<option value="all">Все специалисты</option>'+specialistOptions;
    $("analytics-assignee").innerHTML='<option value="all">Все специалисты</option>'+specialistOptions;
    $("calendar-assignee").innerHTML='<option value="all">Все специалисты</option>'+specialistOptions;
    $("category").innerHTML=categoryOptions(taskCategories);
    $("priority").innerHTML=categoryOptions(taskPriorities);
    ["category-filter","analytics-category"].forEach(id=>$(id).innerHTML='<option value="all">Все категории</option>'+categoryOptions(taskCategories));
    $("calendar-category").innerHTML='<option value="all">Все категории</option>'+categoryOptions(taskCategories);
    ["priority-filter","analytics-priority"].forEach(id=>$(id).innerHTML='<option value="all">Все приоритеты</option>'+categoryOptions(taskPriorities));
    $("calendar-priority").innerHTML='<option value="all">Все приоритеты</option>'+categoryOptions(taskPriorities);
    $("priority").value="Обычный";
    $("template-category").innerHTML=categoryOptions(taskCategories);
    $("template-priority").innerHTML=categoryOptions(taskPriorities);
    renderTemplateAssignees();
    const now=new Date(),monthStart=new Date(now.getFullYear(),now.getMonth(),1);
    const isoLocal=d=>`${d.getFullYear()}-${String(d.getMonth()+1).padStart(2,"0")}-${String(d.getDate()).padStart(2,"0")}`;
    $("analytics-from").value=isoLocal(monthStart);$("analytics-to").value=isoLocal(now);
    $("analytics-refresh").onclick=loadAnalytics;
    $("analytics-export").onclick=exportAnalytics;
    $("analytics-pdf").onclick=exportPdf;
    $("tab-registry").onclick=()=>setManagerTab("registry");
    $("tab-analytics").onclick=()=>setManagerTab("analytics");
    $("tab-templates").onclick=()=>setManagerTab("templates");
    $("tab-calendar").onclick=()=>setManagerTab("calendar");
    $("tab-users").onclick=()=>setManagerTab("users");
    $("calendar-prev").onclick=()=>{calendarViewDate=new Date(calendarViewDate.getFullYear(),calendarViewDate.getMonth()-1,1);renderCalendar();};
    $("calendar-next").onclick=()=>{calendarViewDate=new Date(calendarViewDate.getFullYear(),calendarViewDate.getMonth()+1,1);renderCalendar();};
    $("calendar-today").onclick=()=>{calendarViewDate=new Date();renderCalendar();};
    ["calendar-assignee","calendar-category","calendar-priority"].forEach(id=>$(id).addEventListener("change",renderCalendar));
    $("calendar-grid").addEventListener("click",e=>{const item=e.target.closest("button[data-calendar-task]");if(!item)return;const id=item.dataset.calendarTask;managerTab="registry";$("search").value="";$("filter").value="all";$("assignee-filter").value="all";$("category-filter").value="all";$("priority-filter").value="all";applyManagerTab();renderTasks();const target=document.querySelector(`[data-task-id="${id}"]`);target?.scrollIntoView({behavior:"smooth",block:"center"});if(target){target.classList.add("notification-target");setTimeout(()=>target.classList.remove("notification-target"),1800);}});
    $("template-new").onclick=()=>openTemplateEditor();
    $("user-create-form").onsubmit=createSpecialist;
    $("users-list").addEventListener("click",e=>{
      const button=e.target.closest('button[data-user-action="edit"]');
      if(!button)return;
      openUserEditor(button.dataset.login);
    });
    $("user-edit-cancel").onclick=closeUserEditor;
    $("user-edit-form").onsubmit=async e=>{
      e.preventDefault();
      const form=$("user-edit-form");
      const button=form.querySelector('button[type="submit"]');
      const message=$("user-edit-message");
      const login=$("edit-user-login").value;
      const password=$("edit-user-password").value;
      const payload={
        surname:$("edit-user-surname").value.trim(),
        firstName:$("edit-user-firstname").value.trim(),
        patronymic:$("edit-user-patronymic").value.trim(),
        email:$("edit-user-email").value.trim(),
        enterprise:$("edit-user-enterprise").value.trim(),
        position:$("edit-user-position").value.trim(),
        isActive:$("edit-user-active").checked
      };
      if(password)payload.password=password;
      button.disabled=true;
      message.hidden=true;
      try{
        await api("/api/users/"+encodeURIComponent(login),{
          method:"PUT",
          body:JSON.stringify(payload)
        });
        closeUserEditor();
        await loadUsers();
        alert("Данные учётной записи успешно обновлены.");
      }catch(error){
        message.textContent="Не удалось сохранить изменения: "+error.message;
        message.hidden=false;
      }finally{
        button.disabled=false;
      }
    };
    $("template-repeat-enabled").onchange=syncRepeatControls;
    $("template-repeat-mode").onchange=syncRepeatControls;
    $("template-cancel").onclick=()=>{$("template-form").hidden=true;editingTemplateId=null;};
    $("save-as-template").onclick=()=>{openTemplateEditor(null,true);setManagerTab("templates");};
    $("template-form").onsubmit=async e=>{
      e.preventDefault();const button=$("template-save");button.disabled=true;
      const payload={name:$("template-name").value.trim(),title:$("template-title").value.trim(),description:$("template-description").value,category:$("template-category").value,priority:$("template-priority").value,dueDays:Number($("template-days").value),assignees:selectedTemplateAssignees(),repeatEnabled:$("template-repeat-enabled").checked,repeatMode:$("template-repeat-mode").value,repeatFrequency:$("template-repeat-frequency").value,repeatStart:$("template-repeat-start").value+"T00:00:00",intervalDays:Number($("template-interval-days").value),repeatEndDate:$("template-repeat-end").value?$("template-repeat-end").value+"T00:00:00":null,maxOccurrences:Number($("template-max-occurrences").value)||0};
      try{const url=editingTemplateId?"/api/templates/"+editingTemplateId:"/api/templates";await api(url,{method:editingTemplateId?"PUT":"POST",body:JSON.stringify(payload)});$("template-form").hidden=true;editingTemplateId=null;await loadTemplates();}
      catch(error){alert(error.message);}finally{button.disabled=false;}
    };
    $("templates-list").addEventListener("click",async e=>{
      const button=e.target.closest("button[data-template-action]");if(!button)return;
      const template=templates.find(x=>x.id===button.dataset.id);if(!template)return;
      const action=button.dataset.templateAction;
      if(action==="use"){applyTaskTemplate(template);return;}
      if(action==="edit"){openTemplateEditor(template);return;}
      if(action==="toggle"){button.disabled=true;try{await api("/api/templates/"+template.id+"/recurrence/toggle",{method:"POST"});await loadTemplates();}catch(error){alert(error.message);button.disabled=false;}return;}
      if(action==="skip"&&confirm("Пропустить ближайшее повторение шаблона «"+template.name+"»? Задача за эту дату создана не будет.")){button.disabled=true;try{await api("/api/templates/"+template.id+"/recurrence/skip",{method:"POST"});await loadTemplates();}catch(error){alert(error.message);button.disabled=false;}return;}
      if(action==="stop"&&confirm("Остановить расписание «"+template.name+"» навсегда? Уже созданные задачи останутся в реестре.")){button.disabled=true;try{await api("/api/templates/"+template.id+"/recurrence/stop",{method:"POST"});await loadTemplates();}catch(error){alert(error.message);button.disabled=false;}return;}
      if(action==="delete"&&confirm("Удалить шаблон «"+template.name+"»? Созданные ранее задачи не изменятся.")){
        button.disabled=true;try{await api("/api/templates/"+template.id,{method:"DELETE"});await loadTemplates();}catch(error){alert(error.message);button.disabled=false;}
      }
    });
    $("assignee-fields").addEventListener("change",refreshAssigneeFields);
    $("add-assignee").onclick=()=>{
      const row=document.createElement("div");row.className="assignee-row";
      row.innerHTML='<select class="assignee-select" required aria-label="Дополнительный исполнитель"></select><button class="remove-assignee" type="button" aria-label="Удалить исполнителя" title="Удалить поле">×</button>';
      $("assignee-fields").append(row);refreshAssigneeFields();
    };
    $("assignee-fields").addEventListener("click",e=>{const remove=e.target.closest(".remove-assignee");if(remove){remove.closest(".assignee-row").remove();refreshAssigneeFields();}});
    refreshAssigneeFields();
    $("show-from-template").onclick=async()=>{
      const panel=$("template-quick-panel");
      if(!panel.hidden){panel.hidden=true;return;}
      panel.hidden=false;
      const select=$("quick-template-select");
      select.innerHTML='<option value="">Загрузка шаблонов…</option>';
      $("quick-template-apply").disabled=true;
      try{
        await loadTemplates();
        select.innerHTML='<option value="">'+(templates.length?'Выберите шаблон':'Сохранённых шаблонов пока нет')+'</option>'+templates.map(t=>'<option value="'+safe(t.id)+'">'+safe(t.name)+' — '+safe(t.category)+'</option>').join("");
      }catch(error){select.innerHTML='<option value="">Не удалось загрузить шаблоны</option>';alert(error.message);}
    };
    $("quick-template-select").onchange=()=>{$("quick-template-apply").disabled=!$("quick-template-select").value;};
    $("quick-template-apply").onclick=()=>{
      const template=templates.find(t=>t.id===$("quick-template-select").value);
      if(!template)return;
      $("template-quick-panel").hidden=true;
      applyTaskTemplate(template);
    };
    $("quick-template-close").onclick=()=>$("template-quick-panel").hidden=true;
    $("show-create").onclick=()=>{resetTaskEditor();$("form").hidden=false;$("show-create").hidden=true;$("title").focus();};
    $("cancel-create").onclick=()=>{$("form").hidden=true;$("show-create").hidden=false;resetTaskEditor();};

    $("today").textContent=ruDate.format(new Date());
    $("create").onsubmit=async e=>{
      e.preventDefault();const button=$("create").querySelector('button[type="submit"]');button.disabled=true;
      const assignees=[...$("assignee-fields").querySelectorAll(".assignee-select")].map(o=>o.value).filter(Boolean);
      const dueBy=Object.fromEntries([...$("edit-due-fields").querySelectorAll("[data-edit-due]")].map(input=>[input.dataset.editDue,input.value]));
      const payload={title:$("title").value,description:$("desc").value,due:$("due").value,category:$("category").value,priority:$("priority").value,assignees,dueBy};
      try{
        await api(editingTaskId?"/api/tasks/"+editingTaskId:"/api/tasks",{method:editingTaskId?"PUT":"POST",body:JSON.stringify(payload)});
        e.target.reset();$("category").value="Прочее";$("priority").value="Обычный";setAssigneeValues([]);$("form").hidden=true;$("show-create").hidden=false;resetTaskEditor();$("filter").value="active";await draw();
      }catch(error){alert(error.message);}finally{button.disabled=false;}
    };
    ["search","filter","assignee-filter","category-filter","priority-filter"].forEach(id=>$(id).addEventListener(id==="search"?"input":"change",renderTasks));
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
    const manager=currentRole==="manager";
    const cancelledOption=$("filter").querySelector('option[value="cancelled"]');
    cancelledOption.hidden=!manager;
    if(!manager&&$("filter").value==="cancelled")$("filter").value="active";
    if(!manager){$("form").hidden=true;$("show-create").hidden=true;}else if($("form").hidden){$("show-create").hidden=false;}
    $("assignee-filter-wrap").hidden=!manager;$("stats").hidden=!manager;
    $("welcome-title").textContent=manager?"Задачи службы ОТ":"Мои задачи";
    $("welcome-subtitle").textContent=manager?"Постановка поручений, проверка результатов и контроль исполнения":"Ваши поручения, индивидуальные сроки и результаты проверки";
    $("registry-title").textContent=manager?"Реестр задач":"Мои задачи";
    $("filter").querySelector('option[value="done"]').textContent=manager?"Завершённые (все приняты)":"Завершённые мной (приняты)";
    $("search").placeholder=manager?"Поиск по задачам и исполнителям":"Поиск по моим задачам";
    $("mail-panel").hidden=!manager;
    $("manager-tabs").hidden=!manager;
    if(!manager)managerTab="registry";
    applyManagerTab();
    updateStats(allTasks);renderTasks();
    if(manager&&managerTab==="analytics")await loadAnalytics();
    if(manager&&managerTab==="calendar")renderCalendar();
    if(manager&&managerTab==="templates")await loadTemplates();
    await refreshNotifications();
    if(manager)$("mail").textContent=await(await fetch("/api/mail")).text();
  }catch(error){$("tasks").innerHTML=`<div class="empty-state">Ошибка загрузки: ${safe(error.message)}</div>`;}
}
function applyManagerTab(){
  const manager=currentRole==="manager";
  const analytics=manager&&managerTab==="analytics";
  const templatesTab=manager&&managerTab==="templates";
  const calendarTab=manager&&managerTab==="calendar";
  const usersTab=manager&&managerTab==="users";
  $("registry-panel").hidden=analytics||templatesTab||calendarTab||usersTab;
  $("analytics-panel").hidden=!analytics;
  $("templates-panel").hidden=!templatesTab;
  $("calendar-panel").hidden=!calendarTab;
  $("users-panel").hidden=!usersTab;
  $("tab-registry").classList.toggle("active",!analytics&&!templatesTab&&!calendarTab&&!usersTab);
  $("tab-analytics").classList.toggle("active",analytics);
  $("tab-templates").classList.toggle("active",templatesTab);
  $("tab-calendar").classList.toggle("active",calendarTab);
  $("tab-users").classList.toggle("active",usersTab);
  $("tab-registry").setAttribute("aria-selected",String(!analytics&&!templatesTab&&!calendarTab&&!usersTab));
  $("tab-analytics").setAttribute("aria-selected",String(analytics));
  $("tab-templates").setAttribute("aria-selected",String(templatesTab));
  $("tab-calendar").setAttribute("aria-selected",String(calendarTab));
  $("tab-users").setAttribute("aria-selected",String(usersTab));
}
function setManagerTab(tab){
  if(currentRole!=="manager")return;
  managerTab=["analytics","templates","calendar","users"].includes(tab)?tab:"registry";
  applyManagerTab();
  if(managerTab==="analytics")loadAnalytics();
  if(managerTab==="templates")loadTemplates();
  if(managerTab==="calendar")renderCalendar();
  if(managerTab==="users")loadUsers();
}function calendarEntries(){
  const assignee=$("calendar-assignee").value,category=$("calendar-category").value,priority=$("calendar-priority").value;
  return allTasks.filter(task=>!task.isCancelled).flatMap(task=>(task.assignees||[]).filter(login=>assignee==="all"||login===assignee).map(login=>{
    const due=(task.dueBy||{})[login]||task.due;
    const status=ownAccepted(task,login)?"done":ownSubmitted(task,login)?"review":isOverdue(task,login)?"overdue":"active";
    return {task,login,dueKey:String(due||"").slice(0,10),status};
  })).filter(item=>/^\d{4}-\d{2}-\d{2}$/.test(item.dueKey)&&(category==="all"||(item.task.category||"Прочее")===category)&&(priority==="all"||(item.task.priority||"Обычный")===priority));
}
function renderCalendar(){
  const year=calendarViewDate.getFullYear(),month=calendarViewDate.getMonth();
  const monthStart=new Date(year,month,1),offset=(monthStart.getDay()+6)%7;
  const gridStart=new Date(year,month,1-offset);
  const entries=calendarEntries(),monthKey=String(year)+"-"+String(month+1).padStart(2,"0");
  const monthEntries=entries.filter(item=>item.dueKey.startsWith(monthKey));
  const uniqueTasks=new Set(monthEntries.map(item=>item.task.id));
  const overdue=monthEntries.filter(item=>item.status==="overdue").length;
  $("calendar-month-label").textContent=new Intl.DateTimeFormat("ru-RU",{month:"long",year:"numeric"}).format(monthStart).replace(/^./,c=>c.toLocaleUpperCase("ru-RU"));
  $("calendar-summary").innerHTML='<div class="calendar-summary-card"><span>Задач в месяце</span><strong>'+uniqueTasks.size+'</strong></div><div class="calendar-summary-card"><span>Поручений по срокам</span><strong>'+monthEntries.length+'</strong></div><div class="calendar-summary-card alert"><span>Просрочено</span><strong>'+overdue+'</strong></div>';
  const todayKey=localIsoDate(new Date());
  const cells=[];
  for(let i=0;i<42;i++){
    const day=new Date(gridStart.getFullYear(),gridStart.getMonth(),gridStart.getDate()+i),key=localIsoDate(day);
    const dayEntries=entries.filter(item=>item.dueKey===key).sort((a,b)=>({critical:0,high:1,normal:2,low:3}[({Критический:"critical",Высокий:"high",Обычный:"normal",Низкий:"low"})[a.task.priority||"Обычный"]]??2)-({critical:0,high:1,normal:2,low:3}[({Критический:"critical",Высокий:"high",Обычный:"normal",Низкий:"low"})[b.task.priority||"Обычный"]]??2)||a.task.no-b.task.no);
    const items=dayEntries.slice(0,3).map(item=>'<button type="button" class="calendar-event '+item.status+'" data-calendar-task="'+item.task.id+'" title="№'+item.task.no+' '+safe(item.task.title)+' — '+safe(name(item.login))+'"><span class="calendar-event-title">№'+item.task.no+' '+safe(item.task.title)+'</span><span class="calendar-event-assignee">'+safe(name(item.login))+'</span></button>').join("");
    const more=dayEntries.length>3?'<div class="calendar-more">ещё '+(dayEntries.length-3)+'</div>':"";
    cells.push('<div class="calendar-day '+(day.getMonth()!==month?"outside":"")+(key===todayKey?" today":"")+'" data-date="'+key+'"><div class="calendar-day-number">'+day.getDate()+'</div><div class="calendar-day-events">'+items+more+'</div></div>');
  }
  $("calendar-grid").innerHTML=cells.join("");
}
function analyticsQuery(){
  const from=$("analytics-from").value,to=$("analytics-to").value;
  if(!from||!to)throw Error("Укажите начало и окончание периода.");
  if(from>to)throw Error("Начало периода не может быть позже его окончания.");
  const params=new URLSearchParams({from,to,assignee:$("analytics-assignee").value,status:$("analytics-status").value,category:$("analytics-category").value,priority:$("analytics-priority").value});
  return params;
}
async function loadAnalytics(){
  const button=$("analytics-refresh");button.disabled=true;
  $("analytics-error").hidden=true;
  try{
    const report=await api(`/api/analytics?${analyticsQuery().toString()}`);
    renderAnalytics(report);
  }catch(error){$("analytics-error").textContent=error.message;$("analytics-error").hidden=false;}
  finally{button.disabled=false;}
}
function renderAnalytics(report){
  const s=report.summary||{};
  const values={"an-tasks":s.tasks??0,"an-done":s.completedTasks??0,"an-active":s.activeTasks??0,"an-overdue":s.overdueTasks??0,"an-review":s.reviewTasks??0,"an-assignments":s.assignments??0,"an-accepted":s.acceptedAssignments??0,"an-review-assignments":s.reviewAssignments??0,"an-overdue-assignments":s.overdueAssignments??0,"an-returns":s.returns??0,"an-average":s.averageDays==null?"—":`${s.averageDays} дн.`};
  for(const [id,value] of Object.entries(values))$(id).textContent=value;
  renderStatusChart(s);
  renderPerformanceChart(report.assignees||[]);
  const months=report.monthly||[],maxValue=Math.max(1,...months.flatMap(x=>[x.created||0,x.completed||0]));
  $("analytics-monthly").innerHTML=months.length?months.map(item=>{
    const created=Math.max(0,Number(item.created)||0),completed=Math.max(0,Number(item.completed)||0);
    return `<div class="month-row"><span class="month-label">${safe(item.month)}</span><div class="month-bars"><div class="month-bar created" data-width="${created/maxValue*100}" title="Создано: ${created}"></div><div class="month-bar completed" data-width="${completed/maxValue*100}" title="Завершено: ${completed}"></div></div><span class="month-values">${created} / ${completed}</span></div>`;
  }).join(""):'<div class="analytics-empty">За выбранный период нет данных.</div>';
  requestAnimationFrame(()=>document.querySelectorAll(".month-bar[data-width]").forEach(bar=>{bar.style.width=`${bar.dataset.width}%`;}));
  const people=report.assignees||[];
  $("analytics-assignee-table").innerHTML=people.length?`<table class="analytics-table"><thead><tr><th>Исполнитель</th><th>Поручений</th><th>Принято</th><th>На проверке</th><th>Просрочено</th><th>Возвраты</th><th>Выполнение</th><th>Среднее время</th></tr></thead><tbody>${people.map(x=>`<tr><td>${safe(x.name)}</td><td>${x.assignments}</td><td>${x.accepted}</td><td>${x.onReview}</td><td>${x.overdue}</td><td>${x.returns}</td><td><span class="rate-cell">${x.completionRate}%</span></td><td>${x.averageDays==null?"—":`${x.averageDays} дн.`}</td></tr>`).join("")}</tbody></table>`:'<div class="analytics-empty">Нет поручений по выбранным условиям.</div>';
  const taskRows=report.taskRows||[];
  $("analytics-task-count").textContent=`${taskRows.length} задач`;
  $("analytics-task-table").innerHTML=taskRows.length?`<table class="analytics-table task-report-table"><thead><tr><th>№</th><th>Задача</th><th>Категория</th><th>Приоритет</th><th>Создана</th><th>Срок*</th><th>Статус</th><th>Исполнители</th><th>Принято</th></tr></thead><tbody>${taskRows.map(x=>`<tr><td>${x.no}</td><td>${safe(x.title)}</td><td>${safe(x.category)}</td><td>${safe(x.priority)}</td><td>${date(x.created)}</td><td>${date(x.due)}</td><td>${safe(x.status)}</td><td>${safe(x.assignees)}</td><td>${x.acceptedCount}/${x.assignmentCount}</td></tr>`).join("")}</tbody></table>`:'<div class="analytics-empty">Задач по выбранным условиям нет.</div>';
}
function renderStatusChart(summary){
  $("analytics-status-chart").classList.remove("charts-visible");
  const items=[
    {label:"Завершено",value:Number(summary.completedTasks)||0,color:"#26966a"},
    {label:"В работе",value:Number(summary.activeTasks)||0,color:"#4388c5"},
    {label:"На проверке",value:Number(summary.reviewTasks)||0,color:"#d99a32"},
    {label:"Просрочено",value:Number(summary.overdueTasks)||0,color:"#d45b57"}
  ];
  const total=Number(summary.tasks)||items.reduce((sum,item)=>sum+item.value,0);
  const circumference=2*Math.PI*42;
  let offset=0;
  const circles=items.map(item=>{
    const length=total>0?circumference*item.value/total:0;
    const circle=`<circle class="donut-segment" cx="50" cy="50" r="42" stroke="${item.color}" style="--dash:${length.toFixed(2)};--offset:${(-offset).toFixed(2)}" />`;
    offset+=length;return circle;
  }).join("");
  const legend=items.map(item=>`<div class="status-legend-item"><i style="--legend-color:${item.color}"></i><span>${item.label}</span><strong>${item.value}</strong></div>`).join("");
  $("analytics-status-chart").innerHTML=total?`<div class="status-chart-layout"><div class="donut-wrap"><svg class="status-donut" viewBox="0 0 100 100" role="img" aria-label="Распределение ${total} задач по статусам"><circle class="donut-track" cx="50" cy="50" r="42" />${circles}</svg><div class="donut-center"><strong>${total}</strong><span>задач</span></div></div><div class="status-legend">${legend}</div></div>`:'<div class="analytics-empty">Нет задач за выбранный период.</div>';
  requestAnimationFrame(()=>$("analytics-status-chart").classList.add("charts-visible"));
}
function renderPerformanceChart(people){
  const rows=[...people].sort((a,b)=>(Number(b.completionRate)||0)-(Number(a.completionRate)||0)).slice(0,8);
  $("analytics-performance-chart").classList.remove("charts-visible");
  $("analytics-performance-chart").innerHTML=rows.length?rows.map(person=>{
    const rate=Math.max(0,Math.min(100,Number(person.completionRate)||0));
    return `<div class="performance-row"><div class="performance-label"><strong>${safe(person.name)}</strong><span>${rate}% · ${person.accepted}/${person.assignments}</span></div><div class="performance-track"><div class="performance-fill" data-width="${rate}"></div></div></div>`;
  }).join(""):'<div class="analytics-empty">Нет поручений по выбранным условиям.</div>';
  requestAnimationFrame(()=>{
    $("analytics-performance-chart").classList.add("charts-visible");
    $("analytics-performance-chart").querySelectorAll(".performance-fill[data-width]").forEach(bar=>{bar.style.width=`${bar.dataset.width}%`;});
  });
}

async function exportPdf(){
  const button=$("analytics-pdf"),printWindow=window.open("about:blank","_blank");
  if(!printWindow){alert("Разрешите всплывающие окна для формирования PDF.");return;}
  button.disabled=true;
  printWindow.document.write("<title>Формирование отчёта…</title><p style='font:16px Arial;padding:30px'>Формирование отчёта…</p>");
  try{
    const report=await api(`/api/analytics?${analyticsQuery().toString()}`);
    const s=report.summary||{},people=report.assignees||[],tasks=report.taskRows||[];
    const esc=value=>safe(value);
    const kpis=[["Всего задач",s.tasks],["Завершено",s.completedTasks],["В работе",s.activeTasks],["На проверке",s.reviewTasks],["Просрочено",s.overdueTasks],["Поручений",s.assignments],["Принято поручений",s.acceptedAssignments],["Возвраты",s.returns]];
    const kpiHtml=kpis.map(([label,value])=>`<div class="kpi"><span>${esc(label)}</span><b>${Number(value)||0}</b></div>`).join("");
    const statusRows=[["Завершено",s.completedTasks],["В работе",s.activeTasks],["На проверке",s.reviewTasks],["Просрочено",s.overdueTasks]];
    const statusHtml=statusRows.map(([label,value])=>`<tr><td>${label}</td><td>${Number(value)||0}</td></tr>`).join("");
    const peopleHtml=people.map(x=>`<tr><td>${esc(x.name)}</td><td>${x.assignments}</td><td>${x.accepted}</td><td>${x.onReview}</td><td>${x.overdue}</td><td>${x.completionRate}%</td></tr>`).join("");
    const taskHtml=tasks.map(x=>`<tr><td>${x.no}</td><td>${esc(x.title)}</td><td>${esc(x.category)}</td><td>${esc(x.priority)}</td><td>${esc(date(x.created))}</td><td>${esc(date(x.due))}</td><td>${esc(x.status)}</td><td>${esc(x.assignees)}</td><td>${x.acceptedCount}/${x.assignmentCount}</td></tr>`).join("");
    const monthlyHtml=(report.monthly||[]).map(x=>`<tr><td>${esc(x.month)}</td><td>${x.created}</td><td>${x.completed}</td></tr>`).join("");
    const documentHtml=`<!doctype html><html lang="ru"><head><meta charset="utf-8"><title>Отчёт TaskRegistry</title><style>
      @page{size:A4 landscape;margin:12mm}*{box-sizing:border-box}body{font:10pt Arial,sans-serif;color:#243247;margin:0}
      h1{font-size:21pt;margin:0 0 5px;color:#18324b}h2{font-size:13pt;margin:18px 0 8px;color:#18324b}
      .sub{color:#637386;margin-bottom:16px}.kpis{display:grid;grid-template-columns:repeat(4,1fr);gap:8px;margin:12px 0}
      .kpi{border:1px solid #dce3ea;border-radius:7px;padding:10px}.kpi span{display:block;color:#637386;font-size:9pt}.kpi b{display:block;font-size:20pt;margin-top:5px}
      table{border-collapse:collapse;width:100%;font-size:8.5pt;margin:5px 0 14px}th,td{border:1px solid #dce3ea;padding:6px;text-align:left;vertical-align:top}
      th{background:#edf2f6;color:#18324b}.two{display:grid;grid-template-columns:1fr 1fr;gap:18px}.note{font-size:8pt;color:#637386;margin-top:12px}
      .actions{position:sticky;top:0;background:#fff;padding:10px 0;border-bottom:1px solid #ddd;margin-bottom:15px}
      button{padding:9px 16px;border:0;border-radius:5px;background:#18324b;color:#fff;cursor:pointer}
      @media print{.actions{display:none}body{print-color-adjust:exact;-webkit-print-color-adjust:exact}}
    </style></head><body><div class="actions"><button onclick="window.print()">Печать / Сохранить как PDF</button> <span>В диалоге печати выберите «Сохранить как PDF»</span></div>
      <h1>Отчёт по задачам службы охраны труда</h1><div class="sub">Период с ${esc(date(report.from))} по ${esc(date(report.to))} · Сформировано ${new Date().toLocaleString("ru-RU")}</div>
      <div class="kpis">${kpiHtml}</div><div class="two"><section><h2>Распределение задач</h2><table><thead><tr><th>Статус</th><th>Количество</th></tr></thead><tbody>${statusHtml}</tbody></table>
      <h2>Динамика по месяцам</h2><table><thead><tr><th>Месяц</th><th>Создано</th><th>Завершено</th></tr></thead><tbody>${monthlyHtml}</tbody></table></section>
      <section><h2>Состояние поручений по исполнителям</h2><table><thead><tr><th>Исполнитель</th><th>Поручений</th><th>Принято</th><th>На проверке</th><th>Просрочено</th><th>Выполнение</th></tr></thead><tbody>${peopleHtml}</tbody></table>
      <p class="note">Среднее время выполнения: ${s.averageDays==null?"—":`${s.averageDays} дн.`}. Возвраты на доработку: ${s.returns||0}.</p></section></div>
      <h2>Состав отчёта</h2><table><thead><tr><th>№</th><th>Задача</th><th>Категория</th><th>Приоритет</th><th>Создана</th><th>Срок</th><th>Статус</th><th>Исполнители</th><th>Принято</th></tr></thead><tbody>${taskHtml}</tbody></table>
      <div class="note">Задачи и поручения учитываются по правилам аналитики TaskRegistry. Статусы отражают состояние на момент формирования отчёта.</div></body></html>`;
    printWindow.document.open();printWindow.document.write(documentHtml);printWindow.document.close();
    printWindow.focus();
  }catch(error){printWindow.close();alert(error.message);}
  finally{button.disabled=false;}
}

async function exportAnalytics(){
  const button=$("analytics-export");button.disabled=true;
  try{
    const params=analyticsQuery();
    const response=await fetch(`/api/analytics/export?${params.toString()}`);
    if(!response.ok)throw Error((await response.text())||`Ошибка ${response.status}`);
    const blob=await response.blob(),url=URL.createObjectURL(blob),link=document.createElement("a");
    link.href=url;link.download=`TaskRegistry_report_${$("analytics-from").value}_${$("analytics-to").value}.xlsx`;
    document.body.append(link);link.click();link.remove();URL.revokeObjectURL(url);
  }catch(error){alert(error.message);}
  finally{button.disabled=false;}
}
function renderTasks(){
  const manager=currentRole==="manager",term=$("search").value.trim().toLocaleLowerCase("ru-RU"),filter=$("filter").value,assignee=$("assignee-filter").value,category=$("category-filter").value,priority=$("priority-filter").value;
  let tasks=allTasks.filter(task=>{
    const cancelled=!!task.isCancelled;
    if(filter==="cancelled"){if(!manager||!cancelled)return false;}
    else if(cancelled)return false;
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
    if(category!=="all"&&(task.category||"Прочее")!==category)return false;
    if(priority!=="all"&&(task.priority||"Обычный")!==priority)return false;
    if(term){const hay=[task.title,task.description,...(manager?task.assignees.map(name):[])].join(" ").toLocaleLowerCase("ru-RU");if(!hay.includes(term))return false;}
    return true;
  });
  tasks.sort((a,b)=>{const aOver=manager&&taskOverdue(a)&&!isTaskDone(a),bOver=manager&&taskOverdue(b)&&!isTaskDone(b);return Number(bOver)-Number(aOver)||new Date(b.created)-new Date(a.created);});
  $("tasks").innerHTML=tasks.map(renderTask).join("")||`<div class="empty-state">${filter==="overdue"?"Просроченных задач нет.":filter==="done"?"Завершённых задач пока нет.":filter==="review"?"Работ на проверке нет.":"Задач по выбранным условиям не найдено."}</div>`;
}
function renderTask(task){
  const manager=currentRole==="manager",done=isTaskDone(task),review=hasPendingReview(task),overdue=!done&&!review&&taskOverdue(task);
  const cancelled=!!task.isCancelled;
  const status=cancelled?"Отменена":done?"Завершена":review?"На проверке":overdue?"Просрочена":"В работе";
  const statusClass=cancelled||overdue?"danger":done?"ok":review?"warn":"";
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
    if(submittedFiles.length)html+=`<div class="request submitted-files"><strong>Приложенные результаты:</strong><ul>${submittedFiles.map(f=>`<li><a href="/api/tasks/${task.id}/files/${encodeURIComponent(login)}/${f.id}" target="_blank" rel="noopener">${safe(f.originalName)}</a> <span class="muted">(${(f.size/1024/1024).toFixed(2)} МБ)</span> ${(!manager&&current===login&&isReturned)?`<label class="file-pick file-replace-pick">Заменить<input type="file" class="file-replace-input" data-id="${task.id}" data-login="${safe(login)}" data-file-id="${f.id}" accept=".pdf,.doc,.docx,.xls,.xlsx,.ppt,.pptx,.jpg,.jpeg,.png,.txt"></label><button type="button" class="button reject file-delete-button" data-action="delete-file" data-id="${task.id}" data-login="${safe(login)}" data-file-id="${f.id}">Удалить</button>`:""}</li>`).join("")}</ul></div>`;
    if(manager&&!cancelled&&pending)html+=`<div class="action"><button class="button primary" data-action="decision" data-id="${task.id}" data-login="${safe(login)}" data-approve="true">Согласовать продление</button><button class="button reject" data-action="decision" data-id="${task.id}" data-login="${safe(login)}" data-approve="false">Отклонить</button></div>`;
    if(manager&&!cancelled&&isSubmitted)html+=`<div class="action review-actions"><button class="button primary" data-action="accept" data-id="${task.id}" data-login="${safe(login)}">Принять работу</button><button class="button reject" data-action="return" data-id="${task.id}" data-login="${safe(login)}">Вернуть на доработку</button></div>`;
    if(!manager&&!isAccepted&&!isSubmitted&&!acknowledged)
      html+=`<div class="action"><button class="button primary" data-action="acknowledge" data-id="${task.id}">Принять к исполнению</button></div>`;
    if(!manager&&!isAccepted&&!isSubmitted&&acknowledged){
      if(!pending)html+=`<div class="action"><input type="date" id="date-${task.id}" min="${String(ownDue).slice(0,10)}" aria-label="Новая дата продления"><input id="reason-${task.id}" placeholder="Причина продления" aria-label="Причина продления"><button class="button secondary" data-action="extend" data-id="${task.id}">Запросить продление</button></div>`;
      const selectedFiles=selectedFilesByTask.get(task.id)||[];
      html+=`<div class="action submit-result"><input id="comment-${task.id}" placeholder="Комментарий о выполнении" aria-label="Комментарий о выполнении"><label class="file-pick">Прикрепить файлы<input id="files-${task.id}" type="file" multiple></label><div class="selected-file-list">${selectedFiles.map((f,i)=>`<div class="selected-file-item"><span>${safe(f.name)} <span class="muted">(${(f.size/1024/1024).toFixed(2)} МБ)</span></span><button type="button" class="button reject file-remove-button" data-action="remove-selected-file" data-id="${task.id}" data-index="${i}">Убрать</button></div>`).join("")}</div><button class="button primary" data-action="complete" data-id="${task.id}">${isReturned?"Повторно передать на проверку":"Передать на проверку руководителю"}</button></div>`;
    }
    html+="</div>";return html;
  }).join("");
  const overdueClass=overdue?"overdue-task":done?"completed-task":"";
  const tags=`<div class="task-tags"><span class="task-tag category-tag">${safe(task.category||"Прочее")}</span><span class="task-tag priority-${({ "Низкий":"low","Обычный":"normal","Высокий":"high","Критический":"critical" })[task.priority||"Обычный"]}">${safe(task.priority||"Обычный")} приоритет</span></div>`;
  const managerActions=manager&&!done&&!cancelled?'<div class="task-manager-actions"><button class="button secondary" type="button" data-action="edit-task" data-id="'+task.id+'">Редактировать</button><button class="button reject" type="button" data-action="cancel-task" data-id="'+task.id+'">Отменить задачу</button></div>':"";
  const cancelledNote=cancelled?'<div class="task-cancelled-note">Отменена: '+date(task.cancelledAt)+'. Причина: '+safe(task.cancellationReason||"Не указана")+'</div>':"";
  return `<article data-task-id="${task.id}" class="task ${overdueClass} ${cancelled?"cancelled-task":""}"><div class="task-top"><div><h3><span class="task-number">№${task.no}</span>${safe(task.title)}</h3>${tags}</div><span class="task-status ${statusClass}">${status}</span></div>${task.description?`<p class="task-description">${safe(task.description)}</p>`:""}${cancelledNote}<div class="people-title">${manager?"Исполнители и контроль результатов":"Мой срок и состояние выполнения"}</div><div class="people-grid">${people}</div><div class="task-footer"><button class="button secondary history-toggle" type="button" data-action="history" data-id="${task.id}" aria-expanded="false">История задачи</button><span class="muted">Создана: ${date(task.created)}</span></div>${managerActions}<div class="history-panel" id="history-${task.id}" hidden></div></article>`;
}
$("tasks").addEventListener("change",async e=>{
  const replaceInput=e.target.closest("input.file-replace-input");
  if(replaceInput){
    const file=replaceInput.files?.[0];
    if(!file)return;

    const id=replaceInput.dataset.id;
    const login=replaceInput.dataset.login;
    const fileId=replaceInput.dataset.fileId;
    const task=allTasks.find(x=>x.id===id);
    const attachment=(task?.submissionFiles?.[login]||[]).find(x=>x.id===fileId);

    if(!confirm(`Заменить вложение «${attachment?.originalName||"файл"}» на «${file.name}»?`)){
      replaceInput.value="";
      return;
    }

    const form=new FormData();
    form.append("file",file);

    try{
      replaceInput.disabled=true;
      await api(`/api/tasks/${id}/files/${encodeURIComponent(login)}/${encodeURIComponent(fileId)}`,{
        method:"PUT",
        body:form
      });
      alert("Вложение успешно заменено.");
      await draw();
    }catch(error){
      alert(error.message);
      replaceInput.disabled=false;
      replaceInput.value="";
    }
    return;
  }

  const input=e.target.closest('input[type="file"][id^="files-"]');
  if(!input)return;
  const id=input.id.slice(6);
  const files=selectedFilesByTask.get(id)||[];
  for(const file of input.files){
    if(!files.some(x=>x.name===file.name&&x.size===file.size&&x.lastModified===file.lastModified))files.push(file);
  }
  selectedFilesByTask.set(id,files);
  input.value="";
  await draw();
});
$("tasks").addEventListener("click",async e=>{
  const button=e.target.closest("button[data-action]");if(!button)return;
  const {action,id,login,approve}=button.dataset;button.disabled=true;
  try{
    if(action==="remove-selected-file"){
      const files=selectedFilesByTask.get(id)||[];
      files.splice(Number(button.dataset.index),1);
      selectedFilesByTask.set(id,files);
      await draw();
      return;
    }
    if(action==="delete-file"){
      const task=allTasks.find(x=>x.id===id);
      const attachment=(task?.submissionFiles?.[login]||[]).find(x=>x.id===button.dataset.fileId);
      if(!confirm(`Удалить вложение «${attachment?.originalName||"файл"}»? Оно будет удалено с сервера, а событие останется в истории задачи.`))return;
      await api(`/api/tasks/${id}/files/${encodeURIComponent(login)}/${encodeURIComponent(button.dataset.fileId)}`,{method:"DELETE"});
    }
    if(action==="edit-task"){const task=allTasks.find(x=>x.id===id);if(task)openTaskEditor(task);return;}
    if(action==="cancel-task"){
      const reason=prompt("Укажите причину отмены задачи №"+(allTasks.find(x=>x.id===id)?.no||"")+":","Задача создана по ошибке или необходимость отпала");
      if(reason===null)return;
      if(!confirm("Отменить задачу? Она исчезнет из активного списка, но история и вложения сохранятся."))return;
      await api("/api/tasks/"+id+"/cancel",{method:"POST",body:JSON.stringify({reason})});
    }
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
      for(const file of (selectedFilesByTask.get(id)||[]))form.append("files",file);
      await api(`/api/tasks/${id}/complete`,{method:"POST",body:form});
      selectedFilesByTask.delete(id);
    }
    if(action==="extend"){const dateValue=$(`date-${id}`).value;if(!dateValue)throw Error("Укажите новую дату продления.");await api(`/api/tasks/${id}/extend`,{method:"POST",body:JSON.stringify({date:dateValue,reason:$(`reason-${id}`).value})});}
    if(action==="decision"){const ok=approve==="true";if(!confirm(`${ok?"Согласовать":"Отклонить"} продление срока для ${name(login)}?`))return;await api(`/api/tasks/${id}/decision/${encodeURIComponent(login)}`,{method:"POST",body:JSON.stringify({approve:ok})});}
    if(action==="accept"){if(!confirm(`Принять результат работы специалиста ${name(login)}?`))return;await api(`/api/tasks/${id}/accept/${encodeURIComponent(login)}`,{method:"POST"});}
    if(action==="return"){const comment=prompt(`Укажите замечания для специалиста ${name(login)}:`);if(comment===null)return;await api(`/api/tasks/${id}/return/${encodeURIComponent(login)}`,{method:"POST",body:JSON.stringify({comment})});}
    await draw();
  }catch(error){alert(error.message);}finally{button.disabled=false;}
});
bootAuth();
setInterval(()=>{if(current&&!document.hidden)refreshNotifications();},30000);
