"use strict";

const byId = (id) => document.getElementById(id);
const stages = { inscripcion: "Inscripción", examen: "Examen", control_biometrico: "Control biométrico" };
const search = byId("search-form");
const edit = byId("edit-form");
const dialog = byId("profile");
let page = 1;
let profile;
let listRequest = 0;
let detailRequest = 0;
let overviewRequest = 0;
let view = "dashboard";
let processList = [];
let auditPage = 1;
let auditRequest = 0;
const views = { dashboard: "Panel general", people: "Postulantes", processes: "Procesos de admisión", audit: "Auditoría" };
const workProcess = byId("work-process");
const processDialog = byId("process-dialog");
const downloadDialog = byId("download-dialog");
const processForm = byId("edit-process-form");
let editedProcess;
let syncing = false;
const syncButtons = [...document.querySelectorAll("[data-sync]")];
const downloadPrintsButton = byId("download-prints");

byId("open-download").addEventListener("click", () => {
  if (!downloadDialog.open) downloadDialog.showModal();
});
byId("cancel-download").addEventListener("click", () => downloadDialog.close());
byId("confirm-download").addEventListener("click", () => {
  if (!downloadDialog.open) return;
  downloadDialog.close();
  window.location.assign("descargas/windows");
});

function syncButtonState() {
  for (const button of syncButtons) button.disabled = syncing || !workProcess.value;
  downloadPrintsButton.disabled = syncing || !workProcess.value;
}

downloadPrintsButton.addEventListener("click", async () => {
  const process = workProcess.value;
  if (!process || downloadPrintsButton.disabled) return;
  downloadPrintsButton.disabled = true;
  const original = downloadPrintsButton.textContent;
  byId("list-status").textContent = "Solicitando exportación de huellas…";
  try {
    const started = await api(`/procesos/${process}/huellas-export/jobs`, "POST", {});
    let result;
    do {
      await new Promise((resolve) => setTimeout(resolve, 2000));
      result = await api(`/huellas-export/jobs/${started.job_id}`);
      if (result.status === "processing") {
        downloadPrintsButton.textContent = `Preparando ${result.processed.toLocaleString()}/${result.total.toLocaleString()} · ${result.files.toLocaleString()} imágenes`;
        byId("list-status").textContent = `Preparando huellas: ${result.processed.toLocaleString()}/${result.total.toLocaleString()} postulantes`;
      }
    } while (result.status === "processing");
    if (result.status !== "ready") throw new Error(result.error || "No se pudo preparar el archivo de huellas.");
    byId("list-status").textContent = `ZIP listo: ${result.files.toLocaleString()} imágenes. Iniciando descarga…`;
    window.location.assign(`api/huellas-export/jobs/${started.job_id}/download`);
  } catch (error) {
    byId("list-status").textContent = error.message;
  } finally {
    downloadPrintsButton.disabled = false;
    downloadPrintsButton.textContent = original;
  }
});

async function api(path, method = "GET", data) {
  const response = await fetch("api" + path, {
    method,
    headers: method === "GET" ? {} : { "Content-Type": "application/json", "X-Portal-Action": "1" },
    body: data === undefined ? undefined : JSON.stringify(data),
  });
  if (response.status === 204) return;
  const payload = await response.json();
  if (!response.ok) {
    if (response.status === 401 && path !== "/session") showLogin();
    if (response.status === 405 && path === "/postulantes/actualizar-nombres") {
      throw new Error("La API está ejecutando una versión anterior. Reinicia el servidor y vuelve a intentar.");
    }
    throw new Error(typeof payload.error === "string" ? payload.error : "No se pudo completar la solicitud.");
  }
  return payload;
}

function showLogin() {
  if (dialog.open) dialog.close();
  if (processDialog.open) processDialog.close();
  if (downloadDialog.open) downloadDialog.close();
  profile = undefined;
  listRequest++;
  detailRequest++;
  byId("results").replaceChildren();
  byId("photo").replaceChildren();
  byId("prints").replaceChildren();
  byId("login").hidden = false;
  byId("workspace").hidden = true;
  overviewRequest++;
  auditRequest++;
  processList = [];
  for (const id of ["process-results", "audit-results", "activity-chart"]) byId(id).replaceChildren();
  search.reset();
  byId("global-search").reset();
  workProcess.replaceChildren(option("", "Todas las convocatorias"));
  syncButtonState();
}

function option(value, label) {
  return new Option(label, value);
}

async function showWorkspace(user) {
  byId("account-name").textContent = user.nombre;
  byId("account-initial").textContent = user.nombre.trim().charAt(0).toUpperCase() || "A";
  byId("login").hidden = true;
  byId("workspace").hidden = false;
  byId("workspace-error").textContent = "";
  try {
    await loadProcesses(true);
    navigate("dashboard");
  } catch (error) {
    byId("workspace-error").textContent = error.message;
  }
}

function navigate(nextView) {
  view = nextView;
  byId("workspace-error").textContent = "";
  byId("workspace-tab").textContent = views[view];
  for (const name of Object.keys(views)) {
    byId(name + "-view").hidden = name !== view;
    const button = document.querySelector('[data-view="' + name + '"]');
    if (name === view) button.setAttribute("aria-current", "page");
    else button.removeAttribute("aria-current");
  }
  if (view === "dashboard") loadOverview();
  if (view === "people") loadPeople();
  if (view === "audit") loadAudit();
}

for (const button of document.querySelectorAll("[data-view]")) {
  button.addEventListener("click", () => navigate(button.dataset.view));
}

byId("toggle-sidebar").addEventListener("click", () => {
  const collapsed = byId("workspace").classList.toggle("sidebar-collapsed");
  byId("toggle-sidebar").setAttribute("aria-expanded", String(!collapsed));
});

workProcess.addEventListener("change", () => {
  page = 1;
  syncButtonState();
  if (!syncing) byId("sync-status").textContent = "";
  if (view === "dashboard") loadOverview();
  if (view === "people") loadPeople();
});

byId("global-search").addEventListener("submit", (event) => {
  event.preventDefault();
  search.elements.q.value = event.currentTarget.elements.q.value.trim();
  page = 1;
  navigate("people");
});

byId("refresh-dashboard").addEventListener("click", loadOverview);

async function loadOverview() {
  const request = ++overviewRequest;
  const metrics = { people: "postulantes", admitted: "inscritos", prints: "huellas", observed: "observadas" };
  const active = processList.find((p) => String(p.id) === workProcess.value);
  byId("dashboard-process").textContent = active ? active.nombre : "Todas las convocatorias";
  for (const metric of Object.keys(metrics)) byId("metric-" + metric).textContent = "—";
  const chart = byId("activity-chart");
  chart.textContent = "Cargando actividad…";
  try {
    const summary = await api("/panel" + (active ? "?proceso=" + active.id : ""));
    if (request !== overviewRequest) return;
    for (const [metric, key] of Object.entries(metrics)) {
      byId("metric-" + metric).textContent = summary[key].toLocaleString("es-PE");
    }
    const maximum = Math.max(1, ...summary.actividad.map((day) => day.total));
    chart.replaceChildren(...summary.actividad.map((day) => {
      const column = document.createElement("div");
      const value = document.createElement("strong");
      value.textContent = day.total;
      const bar = document.createElement("meter");
      bar.max = maximum;
      bar.value = day.total;
      bar.setAttribute("aria-label", day.dia + ": " + day.total + " capturas");
      const date = document.createElement("small");
      date.textContent = day.dia.slice(8) + "/" + day.dia.slice(5, 7);
      column.append(value, bar, date);
      return column;
    }));
  } catch (error) {
    if (request === overviewRequest) chart.textContent = error.message;
  }
}

async function loadProcesses(chooseLatest = false) {
  processList = await api("/procesos");
  const selected = workProcess.value;
  const activeProcesses = processList.filter((p) => p.estado === "activo");
  workProcess.replaceChildren(option("", "Todas las convocatorias"),
    ...activeProcesses.map((p) => option(p.id, p.codigo + " · " + p.nombre)));
  const selectedIsAvailable = !selected || activeProcesses.some((p) => String(p.id) === selected);
  workProcess.value = chooseLatest || !selectedIsAvailable ? String(activeProcesses[0]?.id ?? "") : selected;
  syncButtonState();
  byId("process-results").replaceChildren(...processList.map((p) => {
    const state = document.createElement("span");
    state.className = "process-status" + (p.estado === "archivado" ? " archived" : "");
    state.textContent = p.estado;
    const stateCell = cell("");
    stateCell.append(state);
    const action = cell("");
    const button = document.createElement("button");
    button.className = "quiet";
    button.textContent = "Editar";
    button.addEventListener("click", () => {
      editedProcess = p.id;
      processForm.elements.nombre.value = p.nombre;
      processForm.elements.estado.value = p.estado;
      byId("process-code").textContent = "Convocatoria " + p.codigo;
      byId("edit-process-status").textContent = "";
      processDialog.showModal();
    });
    action.append(button);
    const row = document.createElement("tr");
    row.append(cell(p.codigo), cell(p.nombre), stateCell, action);
    return row;
  }));
}

byId("close-process").addEventListener("click", () => processDialog.close());
processForm.addEventListener("submit", async (event) => {
  event.preventDefault();
  const button = processForm.querySelector('button[type="submit"], button.primary');
  button.disabled = true;
  try {
    await api("/procesos/" + editedProcess, "PUT", Object.fromEntries(new FormData(processForm)));
    await loadProcesses();
    processDialog.close();
  } catch (error) {
    byId("edit-process-status").textContent = error.message;
  } finally {
    button.disabled = false;
  }
});

async function loadAudit() {
  const request = ++auditRequest;
  const statuses = { actualizar_persona: "Edición de postulante", actualizar_proceso: "Edición de convocatoria" };
  byId("audit-status").textContent = "Cargando cambios…";
  byId("audit-previous").disabled = true;
  byId("audit-next").disabled = true;
  try {
    const result = await api("/auditoria?pagina=" + auditPage);
    if (request !== auditRequest) return;
    byId("audit-results").replaceChildren(...result.filas.map((entry) => {
      const row = document.createElement("tr");
      const date = new Date(entry.fecha).toLocaleString("es-PE");
      row.append(cell(date), cell(entry.actor), cell(statuses[entry.accion] || entry.accion));
      return row;
    }));
    byId("audit-status").textContent = result.filas.length ? "" : "Todavía no hay cambios registrados.";
    byId("audit-page").textContent = "Página " + auditPage;
    byId("audit-previous").disabled = auditPage === 1;
    byId("audit-next").disabled = !result.siguiente;
  } catch (error) {
    if (request === auditRequest) byId("audit-status").textContent = error.message;
  }
}

byId("audit-previous").addEventListener("click", () => { auditPage--; loadAudit(); });
byId("audit-next").addEventListener("click", () => { auditPage++; loadAudit(); });

byId("login-form").addEventListener("submit", async (event) => {
  event.preventDefault();
  const form = event.currentTarget;
  const button = form.querySelector("button");
  byId("login-error").textContent = "";
  button.disabled = true;
  try {
    const data = Object.fromEntries(new FormData(form));
    const user = await api("/session", "POST", data);
    form.reset();
    await showWorkspace(user);
  } catch (error) {
    byId("login-error").textContent = error.message;
  } finally {
    button.disabled = false;
  }
});

byId("logout").addEventListener("click", async () => {
  try {
    await api("/session", "DELETE");
    showLogin();
  } catch (error) {
    byId("workspace-error").textContent = error.message;
  }
});

function cell(value) {
  const element = document.createElement("td");
  element.textContent = value;
  return element;
}

function personName(person) {
  return [person.nombres, person.apellidos].filter(Boolean).join(" ").trim() || "Nombre no disponible";
}

async function loadPeople(resolveMissing = true) {
  const request = ++listRequest;
  const params = new URLSearchParams(new FormData(search));
  if (workProcess.value) params.set("proceso", workProcess.value);
  params.set("pagina", page);
  byId("list-status").textContent = "Cargando postulantes…";
  byId("previous").disabled = true;
  byId("next").disabled = true;
  try {
    const result = await api("/postulantes?" + params);
    if (request !== listRequest) return;
    byId("results").replaceChildren(...result.filas.map((person) => {
      const row = document.createElement("tr");
      const action = cell("");
      const button = document.createElement("button");
      button.className = "quiet";
      button.textContent = "Gestionar";
      button.setAttribute("aria-label", "Gestionar ficha de " + personName(person));
      button.addEventListener("click", () => openProfile(person));
      action.append(button);
      const admission = cell("");
      const badge = document.createElement("span");
      badge.className = "admission-status";
      if (person.estado_inscripcion?.toUpperCase() === "INSCRITO") badge.classList.add("confirmed");
      badge.textContent = person.estado_inscripcion || "Sin consultar";
      admission.append(badge);
      row.append(cell(person.dni), cell(person.nombres?.trim() || "—"), cell(person.apellidos?.trim() || "—"),
        cell(person.nombre_inscripcion || "—"), admission, action);
      return row;
    }));
    byId("list-status").textContent = result.filas.length ? "" : "No se encontraron postulantes.";
    byId("people-count").textContent = (result.total ?? result.filas.length).toLocaleString("es-PE") + " postulantes";
    byId("page-number").textContent = "Página " + page;
    byId("previous").disabled = page === 1;
    byId("next").disabled = !result.siguiente;
    const missing = result.filas.filter((person) => !person.nombres.trim() || !person.apellidos.trim());
    if (resolveMissing && !syncing && workProcess.value && missing.length) {
      byId("list-status").textContent = "Consultando nombres en Admisión…";
      try {
        const result = await api("/postulantes/actualizar-nombres", "POST", {
          proceso: Number(workProcess.value), personas: missing.map((person) => person.id),
        });
        if (request !== listRequest) return;
        if (result.actualizados) await loadPeople(false);
        else byId("list-status").textContent = "Admisión no devolvió nombres para las fichas pendientes.";
      } catch (error) {
        if (request === listRequest) byId("list-status").textContent = "No se pudieron consultar los nombres. " + error.message;
      }
    }
  } catch (error) {
    if (request !== listRequest) return;
    byId("results").replaceChildren();
    byId("list-status").textContent = error.message;
  }
}

async function syncPeople(mode) {
  const process = workProcess.value;
  if (!process || syncing) return;
  syncing = true;
  syncButtonState();
  const status = byId("sync-status");
  const actions = mode === "todo" ? ["nombres", "inscritos"] : [mode];
  let updated = 0;
  let checked = 0;
  let confirmed = 0;
  let errorMessage = "";
  try {
    for (let current = 1; current <= 10000 && workProcess.value === process; current++) {
      status.textContent = "Sincronizando convocatoria · página " + current + "…";
      const batch = await api("/postulantes?" + new URLSearchParams({proceso: process, pagina: current}));
      const ids = batch.filas.map((person) => person.id);
      if (ids.length) {
        for (const action of actions) {
          const result = await api("/postulantes/actualizar-nombres", "POST", {
            proceso: Number(process), personas: ids, accion: action,
          });
          updated += result.actualizados || 0;
          checked += result.consultados || 0;
          confirmed += result.confirmados || 0;
        }
      }
      if (!batch.siguiente) break;
    }
  } catch (error) {
    errorMessage = "La sincronización se interrumpió. " + error.message;
  } finally {
    syncing = false;
    syncButtonState();
  }
  if (workProcess.value !== process) {
    status.textContent = "";
    return;
  }
  const summary = [];
  if (actions.includes("nombres")) summary.push("Nombres actualizados: " + updated);
  if (actions.includes("inscritos")) summary.push("DNI consultados: " + checked, "Inscritos confirmados: " + confirmed);
  status.textContent = [errorMessage, summary.join(" · ")].filter(Boolean).join(" ");
  if (view === "people" && !byId("workspace").hidden) await loadPeople(false);
}

for (const button of syncButtons) button.addEventListener("click", () => syncPeople(button.dataset.sync));
byId("refresh-people").addEventListener("click", () => loadPeople(false));

search.addEventListener("submit", (event) => {
  event.preventDefault();
  page = 1;
  loadPeople();
});
byId("previous").addEventListener("click", () => { page--; loadPeople(); });
byId("next").addEventListener("click", () => { page++; loadPeople(); });
byId("close-profile").addEventListener("click", () => dialog.close());
dialog.addEventListener("close", () => {
  detailRequest++;
  profile = undefined;
  byId("photo").replaceChildren();
  byId("prints").replaceChildren();
});

async function openProfile(person) {
  const request = ++detailRequest;
  byId("profile-name").textContent = personName(person);
  byId("profile-dni").textContent = "DNI " + person.dni;
  byId("profile-error").textContent = "Cargando ficha…";
  byId("save-status").textContent = "";
  byId("profile-content").hidden = true;
  dialog.showModal();
  try {
    const result = await api("/postulantes/" + person.id);
    if (request !== detailRequest) return;
    profile = result;
    byId("profile-name").textContent = personName(profile);
    edit.elements.nombres.value = profile.nombres;
    edit.elements.apellidos.value = profile.apellidos;
    byId("stage").value = "";
    byId("profile-error").textContent = "";
    byId("profile-content").hidden = false;
    renderEvidence();
  } catch (error) {
    if (request === detailRequest) byId("profile-error").textContent = error.message;
  }
}

function image(url, label) {
  const img = document.createElement("img");
  img.alt = label;
  img.loading = "lazy";
  img.addEventListener("error", () => {
    const fallback = document.createElement("p");
    fallback.textContent = "Imagen no disponible.";
    img.replaceWith(fallback);
  });
  img.src = url;
  return img;
}

function renderEvidence() {
  const process = workProcess.value;
  const stage = byId("stage").value;
  const photoProcess = process || processList.find((p) => profile.procesos.some((item) => item.id === p.id))?.id;
  const photo = byId("photo");
  photo.replaceChildren();
  if (photoProcess) photo.append(image("api/postulantes/" + profile.id + "/foto/" + photoProcess, "Foto del postulante"));
  else photo.textContent = "Foto no disponible.";
  const prints = profile.huellas.filter((h) => (!process || String(h.proceso) === process) && (!stage || h.tipo === stage));
  byId("prints").replaceChildren(...prints.map((h) => {
    const card = document.createElement("article");
    card.className = "print";
    const hand = document.createElement("strong");
    hand.textContent = [h.mano, h.dedo].filter(Boolean).join(" · ");
    const metadata = document.createElement("small");
    const enrollment = profile.procesos.find((p) => p.id === h.proceso);
    metadata.textContent = [stages[h.tipo] || h.tipo, enrollment?.codigo, h.estado, h.fecha?.slice(0, 10)]
      .filter(Boolean).join(" · ");
    card.append(image(h.url, "Huella " + h.mano), hand, metadata);
    return card;
  }));
  if (!prints.length) byId("prints").textContent = "Sin huellas para esta consulta.";
}

byId("stage").addEventListener("change", renderEvidence);
edit.addEventListener("submit", async (event) => {
  event.preventDefault();
  const request = detailRequest;
  const button = edit.querySelector("button");
  button.disabled = true;
  byId("save-status").textContent = "Guardando…";
  try {
    const result = await api("/postulantes/" + profile.id, "PUT", Object.fromEntries(new FormData(edit)));
    if (request === detailRequest) {
      byId("profile-name").textContent = result.nombres + " " + result.apellidos;
      byId("save-status").textContent = "Cambios guardados.";
    }
    if (!byId("workspace").hidden) await loadPeople();
  } catch (error) {
    if (request === detailRequest) byId("save-status").textContent = error.message;
  } finally {
    button.disabled = false;
  }
});

api("/session").then(showWorkspace).catch(showLogin);
