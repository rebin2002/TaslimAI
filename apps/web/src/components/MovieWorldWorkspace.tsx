"use client";

import { MoviePhotoPicker } from "./MoviePhotoPicker";
import { movieShotLabel } from "@/lib/movieShotTitle";
import Image from "next/image";
import Link from "next/link";
import { assetFileUrl } from "@/lib/apiBase";
import { useEffect, useMemo, useRef, useState } from "react";
import { ArrowUpRight, Check, Compass, DoorOpen, Image as ImageIcon, LockKeyhole, MapPin, Package, Pencil, Plus, Route, Save, ShieldCheck, Sparkles, Sun, Theater } from "lucide-react";
import { useLocale } from "@/components/LocaleProvider";
import { api, type MovieLocation, type MovieLocationGeographyEntry, type MovieLocationGeographyOpening, type MovieLocationGeographyPath, type MovieLocationGeographySheet, type MovieProp, type MovieProjectPhoto, type MovieSet, type MovieWorldAsset, type MovieWorldReference, type MovieWorldWorkspace as WorldData } from "@/lib/api";
import { translateMovieWorld } from "@/lib/movieWorldI18n";

// Kept local to the room so the rest of the Movie project does not need the complete graph.
type Room = "locations" | "sets" | "props";
type Entity = MovieLocation | MovieSet | MovieProp;
type FormState = { name: string; description: string; visualContinuityNotes: string; category: string; environmentType: string; movieLocationId: string; visualDescription: string; timeOfDay: string; weather: string; continuityNotes: string; referenceAssetId: string };

const rooms: { id: Room; label: string; icon: typeof MapPin; hint: string }[] = [
  { id: "locations", label: "locations", icon: MapPin, hint: "locationsHint" },
  { id: "sets", label: "sets", icon: Theater, hint: "setsHint" },
  { id: "props", label: "props", icon: Package, hint: "propsHint" },
];

const emptyForm: FormState = { name: "", description: "", visualContinuityNotes: "", category: "", environmentType: "practical", movieLocationId: "", visualDescription: "", timeOfDay: "", weather: "", continuityNotes: "", referenceAssetId: "" };

export function isMovieWorldForProject(data: Pick<WorldData, "movieProjectId"> | null, requestedMovieProjectId: string): boolean {
  return data?.movieProjectId === requestedMovieProjectId;
}

export function movieWorldProjectSwitchReset() {
  return {
    data: null as WorldData | null,
    room: "locations" as Room,
    selectedId: null as string | null,
    form: { ...emptyForm },
    editing: false,
    creating: false,
    saving: false,
    addingReference: false,
    referenceName: "",
    referenceKind: "moodboard",
    referenceAssetId: "",
    error: "",
  };
}

function formFor(room: Room, selected: Entity): FormState {
  if (room === "locations") { const location = selected as MovieLocation; return { ...emptyForm, name: location.name, description: location.description, visualContinuityNotes: location.visualContinuityNotes ?? "", referenceAssetId: location.referenceAssetId ?? "" }; }
  if (room === "sets") { const set = selected as MovieSet; return { ...emptyForm, name: set.name, description: set.description, environmentType: set.environmentType, movieLocationId: set.movieLocationId ?? "", visualDescription: set.visualDescription ?? "", timeOfDay: set.timeOfDay ?? "", weather: set.weather ?? "", continuityNotes: set.continuityNotes ?? "", referenceAssetId: set.referenceAssetId ?? "" }; }
  const prop = selected as MovieProp;
  return { ...emptyForm, name: prop.name, description: prop.description, category: prop.category ?? "", continuityNotes: prop.continuityNotes ?? "", referenceAssetId: prop.referenceAssetId ?? "" };
}

function assetLabel(assetId: string | null | undefined, assets: MovieWorldAsset[]) {
  return assets.find((asset) => asset.id === assetId);
}

export function MovieWorldWorkspace({ projectId }: { projectId: string }) {
  // A project switch starts a fresh view synchronously in reconciliation, not only after its
  // request succeeds. This also makes A→B→A own a new A state while keeping mutation fences local.
  return <MovieWorldProjectWorkspace key={projectId} projectId={projectId} />;
}

function MovieWorldProjectWorkspace({ projectId }: { projectId: string }) {
  const { t } = useLocale();
  // Round-20 review fence: one token object is minted per project (re)load by the effect below.
  // In-flight Movie World mutation continuations compare against it before applying shared parent
  // state, keeping old-project records, selection, edit flags, or errors out of the new project.
  // API calls retain their originating IDs; only client-state application is fenced.
  const worldLoadRef = useRef({ projectId, generation: 0 });
  // Child panels capture this render's token so their delayed onSaved/onChange callbacks cannot
  // apply a result to a later project load, including when A is revisited after A→B→A.
  const renderedWorldLoad = worldLoadRef.current;
  const [data, setData] = useState<WorldData | null>(null);
  const [room, setRoom] = useState<Room>("locations");
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [form, setForm] = useState<FormState>(emptyForm);
  const [editing, setEditing] = useState(false);
  const [creating, setCreating] = useState(false);
  const [saving, setSaving] = useState(false);
  const [addingReference, setAddingReference] = useState(false);
  const [referenceName, setReferenceName] = useState("");
  const [referenceKind, setReferenceKind] = useState("moodboard");
  const [referenceAssetId, setReferenceAssetId] = useState("");
  const [error, setError] = useState("");

  useEffect(() => {
    worldLoadRef.current = { projectId, generation: worldLoadRef.current.generation + 1 };
    let mounted = true;
    void api.getMovieWorld(projectId).then((result) => {
      if (!mounted) return;
      const reset = movieWorldProjectSwitchReset();
      setData(result);
      setRoom(reset.room);
      setSelectedId(reset.selectedId);
      setForm(reset.form);
      setEditing(reset.editing);
      setCreating(reset.creating);
      setSaving(reset.saving);
      setAddingReference(reset.addingReference);
      setReferenceName(reset.referenceName);
      setReferenceKind(reset.referenceKind);
      setReferenceAssetId(reset.referenceAssetId);
      setError(reset.error);
      const first = result.world.locations[0];
      if (first) { setSelectedId(first.id); setForm(formFor("locations", first)); }
    }).catch((cause) => {
      if (!mounted) return;
      setSaving(false);
      setError(cause instanceof Error ? cause.message : "The World room could not be loaded.");
    });
    return () => { mounted = false; };
  }, [projectId]);

  const records = useMemo<Entity[]>(() => data ? room === "locations" ? data.world.locations : room === "sets" ? data.world.sets : data.world.props : [], [data, room]);
  const selected = records.find((item) => item.id === selectedId) ?? records[0] ?? null;
  const selectedSet = room === "sets" && selected && "variations" in selected ? selected : null;
  const selectedAssetId = selected && "referenceAssetId" in selected ? selected.referenceAssetId : null;
  const selectedAsset = assetLabel(selectedAssetId, data?.assets ?? []);

  function selectRoom(nextRoom: Room) {
    setRoom(nextRoom);
    const next = nextRoom === "locations" ? data?.world.locations[0] : nextRoom === "sets" ? data?.world.sets[0] : data?.world.props[0];
    setSelectedId(next?.id ?? null);
    setForm(next ? formFor(nextRoom, next) : emptyForm);
    setEditing(false);
  }

  function startCreate() { setCreating(true); setEditing(true); setSelectedId(null); setForm(emptyForm); setError(""); }
  function startEdit() { if (selected) { setForm(formFor(room, selected)); setCreating(false); setEditing(true); setError(""); } }
  function setField(key: keyof FormState, value: string) { setForm((current) => ({ ...current, [key]: value })); }

  // The world response only includes linked assets. Keep a picked thumbnail
  // available across local saves without fetching the library on every load.
  function rememberPhoto({ id, name, assetType, mimeType, hasFile, canPreview }: MovieWorldAsset) {
    const photo = { id, name, assetType, mimeType, hasFile, canPreview };
    setData(current => current ? { ...current, assets: [photo, ...current.assets.filter(item => item.id !== id)] } : current);
  }

  async function save() {
    if (!data || !form.name.trim() || !form.description.trim()) return;
    const origin = worldLoadRef.current;
    const stale = () => worldLoadRef.current !== origin;
    setSaving(true); setError("");
    try {
      const projectPhotoFileId = room === "props" && form.referenceAssetId.startsWith("file:") ? form.referenceAssetId.slice(5) : null;
      const referenceAssetId = projectPhotoFileId ? null : form.referenceAssetId.trim() || null;
      const propInput = { name: form.name, description: form.description, category: form.category || null, continuityNotes: form.continuityNotes || null, referenceAssetId, projectPhotoFileId };
      if (creating) {
        const created = room === "locations"
          ? await api.addMovieLocation(projectId, { name: form.name, description: form.description, visualContinuityNotes: form.visualContinuityNotes || null, referenceAssetId })
          : room === "sets"
            ? await api.addMovieSet(projectId, { name: form.name, description: form.description, environmentType: form.environmentType, movieLocationId: form.movieLocationId || null, visualDescription: form.visualDescription || null, timeOfDay: form.timeOfDay || null, weather: form.weather || null, continuityNotes: form.continuityNotes || null, referenceAssetId })
            : await api.addMovieProp(projectId, propInput);
        // The create was answered after the user moved to another project: the durable write
        // already happened server-side under the originating project, but appending its record
        // (or stealing the selection/edit state) into whatever data is loaded now is the wrong
        // project's view. Drop the frame; the next project's own load renders the truth.
        if (stale()) return;
        setData((current) => current ? { ...current, world: { ...current.world, [room]: [...(current.world[room] as Entity[]), created] } } : current);
        setSelectedId(created.id); setCreating(false); setEditing(false);
      } else if (selected) {
        const updated = room === "locations"
          ? await api.updateMovieLocation(selected.id, { name: form.name, description: form.description, visualContinuityNotes: form.visualContinuityNotes || null, referenceAssetId })
          : room === "sets"
            ? await api.updateMovieSet(selected.id, { name: form.name, description: form.description, environmentType: form.environmentType, movieLocationId: form.movieLocationId || null, visualDescription: form.visualDescription || null, timeOfDay: form.timeOfDay || null, weather: form.weather || null, continuityNotes: form.continuityNotes || null, referenceAssetId })
            : await api.updateMovieProp(selected.id, propInput);
        if (stale()) return; // see the create arm above: never rewrites the newly loaded project
        setData((current) => current ? { ...current, world: { ...current.world, [room]: (current.world[room] as Entity[]).map((item) => item.id === updated.id ? updated : item) } } : current);
        setEditing(false);
      }
      if (projectPhotoFileId) {
        const refreshed = await api.getMovieWorld(projectId);
        if (!stale()) setData(refreshed);
      }
    } catch (cause) {
      // A failure of the old project's request must not paint an error onto the new project.
      if (!stale()) setError(cause instanceof Error ? cause.message : "The World record could not be saved.");
    } finally {
      // The new project may itself be mid-save; only the request that owned the spinner clears it.
      if (!stale()) setSaving(false);
    }
  }

  async function saveReference() {
    if (!data || !referenceName.trim()) return;
    const origin = worldLoadRef.current;
    const stale = () => worldLoadRef.current !== origin;
    setSaving(true); setError("");
    try {
      const reference = await api.addMovieWorldReference(projectId, { name: referenceName.trim(), kind: referenceKind, assetId: referenceAssetId || null });
      if (stale()) return; // the reference belongs to the project we left, not the one now shown
      setData((current) => current ? { ...current, world: { ...current.world, references: [...current.world.references, reference] } } : current);
      setReferenceName(""); setReferenceAssetId(""); setAddingReference(false);
    } catch (cause) {
      if (!stale()) setError(cause instanceof Error ? cause.message : "The visual reference could not be registered.");
    } finally {
      if (!stale()) setSaving(false);
    }
  }

  if (!data || !isMovieWorldForProject(data, projectId)) return <div className="movie-world-loading"><span className="loading-spinner" /><p>{error || t("movieBody.loading")}</p></div>;

  const usages = data.usageDetails.filter((usage) => usage.entityType === (room === "locations" ? "location" : room === "sets" ? "set" : "prop") && usage.entityId === selected?.id);
  const refs = data.world.references;

  return <div className="movie-world-room">
    <header className="movie-world-project-heading"><span className="movie-workspace-kicker">{t("movieModule.world.label")} · {data.status}</span><h1>{data.title}</h1><p>{data.description}</p></header>
    <section className="movie-world-hero">
      <div><span className="movie-workspace-kicker">{t("movieBody.world.visualRoom")}</span><h3>{t("movieBody.world.heroTitle")}</h3><p>{t("movieBody.world.heroText")}</p></div>
      <div className="movie-world-signal"><Sparkles size={18} /><span>{data.world.locks.length} {t("movieBody.world.activeLocks")}</span><strong>{data.world.references.length} {t("movieBody.world.references")}</strong></div>
    </section>
    <nav className="movie-world-room-nav" aria-label={t("movieDeep.worldRooms")}>{rooms.map((item) => { const Icon = item.icon; const count = item.id === "locations" ? data.world.locations.length : item.id === "sets" ? data.world.sets.length : data.world.props.length; return <button key={item.id} type="button" className={room === item.id ? "is-active" : ""} onClick={() => selectRoom(item.id)}><Icon size={15} /><span><strong>{t(`movieBody.world.${item.label}`)}</strong><small>{t(`movieBody.world.${item.hint}`)}</small></span><em>{count}</em></button>; })}</nav>
    <div className="movie-world-layout">
      <section className="movie-world-collection"><div className="movie-world-section-head"><div><span className="movie-workspace-kicker">{rooms.find((item) => item.id === room)?.label}</span><h4>{records.length ? `${records.length} ${t("movieBody.world.records")}` : t("movieBody.world.start")}</h4></div><button type="button" className="movie-world-add" onClick={startCreate}><Plus size={14} /> {t("movieBody.new")}</button></div>
        {records.length ? <div className="movie-world-list">{records.map((item) => { const refAsset = assetLabel("referenceAssetId" in item ? item.referenceAssetId : null, data.assets); const locked = data.world.locks.some((lock) => lock.entityId === item.id); return <button type="button" key={item.id} className={`movie-world-list-item ${selected?.id === item.id ? "is-selected" : ""}`} onClick={() => { setSelectedId(item.id); setForm(formFor(room, item)); setEditing(false); }}><span className="movie-world-list-image">{refAsset?.canPreview ? <ImageIcon size={16} aria-hidden="true" /> : room === "locations" ? <MapPin size={16} /> : room === "sets" ? <Theater size={16} /> : <Package size={16} />}</span><span><strong>{item.name}</strong><small>{"category" in item ? item.category || "Continuity prop" : "environmentType" in item ? item.environmentType : "Physical location"}</small></span>{locked && <LockKeyhole size={13} className="is-locked" />}</button>; })}</div> : <div className="movie-world-empty"><MapPin size={19} /><strong>{t("movieBody.noRecords")}</strong><p>{t("movieBody.world.addFirst")}</p><button type="button" className="movie-world-add" onClick={startCreate}><Plus size={14} /> {t("movieBody.new")}</button></div>}
      </section>
      <section className="movie-world-inspector">
        {editing ? <WorldEditor projectId={projectId} room={room} form={form} locations={data.world.locations} source={data} rememberPhoto={rememberPhoto} onChange={setField} onCancel={() => { setEditing(false); setCreating(false); }} onSave={() => void save()} saving={saving} /> : selected ? <><div className="movie-world-inspector-head"><div><span className="movie-workspace-kicker">{room.slice(0, -1)} identity</span><h3>{selected.name}</h3></div><button type="button" className="movie-world-edit" onClick={startEdit}><Pencil size={13} /> {t("movieBody.edit")}</button></div><p className="movie-world-description">{selected.description}</p><div className="movie-world-note-grid">{room === "locations" ? <Note label="Production / visual notes" value={(selected as MovieLocation).visualContinuityNotes} /> : room === "sets" ? <><Note label="Environment" value={(selected as MovieSet).environmentType} /><Note label="Visual direction" value={(selected as MovieSet).visualDescription} /><Note label="Time / weather" value={[(selected as MovieSet).timeOfDay, (selected as MovieSet).weather].filter(Boolean).join(" · ")} /><Note label="Continuity" value={(selected as MovieSet).continuityNotes} /></> : <><Note label="Ownership / usage context" value={(selected as MovieProp).category} /><Note label="Continuity" value={(selected as MovieProp).continuityNotes} /></>}</div>{selectedAsset && <AssetChip asset={selectedAsset} showPhoto />}{room === "locations" && <GeographySheetPanel key={`${selected.id}:${(selected as MovieLocation).geographySheet?.updatedAt ?? "empty"}`} location={selected as MovieLocation} source={data} rememberPhoto={rememberPhoto} onSaved={(sheet) => { if (worldLoadRef.current !== renderedWorldLoad) return; setData((current) => current ? { ...current, world: { ...current.world, locations: current.world.locations.map((item) => item.id === selected.id ? { ...item, geographySheet: sheet } : item) } } : current); }} />}{selectedSet && <VariationRail set={selectedSet} onChange={(updated) => { if (worldLoadRef.current !== renderedWorldLoad) return; setData((current) => current ? { ...current, world: { ...current.world, sets: current.world.sets.map((item) => item.id === updated.id ? updated : item) } } : current); }} />}</> : <div className="movie-world-empty"><Sparkles size={20} /><strong>{t("movieBody.world.chooseRecord")}</strong><p>{t("movieBody.productionIdentity")}</p></div>}
        {selected && <UsageRail usages={usages} />}
      </section>
    </div>
    <div className="movie-world-bottom-grid"><section className="movie-world-support-card"><div className="movie-world-card-head"><div><span className="movie-workspace-kicker">{t("movieBody.world.referenceLibrary")}</span><h4>{t("movieBody.world.visualAnchors")}</h4></div><div className="movie-world-card-actions"><Link href="/assets"><ArrowUpRight size={14} /> {t("movieBody.world.openLibrary")}</Link><button type="button" className="movie-world-inline-add" onClick={() => setAddingReference((value) => !value)}><Plus size={12} /> {t("movieBody.world.registered")}</button></div></div>{addingReference && <div className="movie-world-reference-form"><input value={referenceName} onChange={(event) => setReferenceName(event.target.value)} placeholder={t("movieDeep.assetLibraryReuse")} /><select value={referenceKind} onChange={(event) => setReferenceKind(event.target.value)}><option value="moodboard">Moodboard</option><option value="location">{t("movieBody.world.locations")}</option><option value="set">{t("movieBody.world.sets")}</option><option value="prop">{t("movieBody.world.props")}</option><option value="continuity">{t("movieBody.continuity")}</option></select>
      <WorldReferenceField source={data} rememberPhoto={rememberPhoto} value={referenceAssetId}
        label={t("movieBody.world.referenceAsset")} empty={t("movieDeep.noAssetSelected")}
        onChange={setReferenceAssetId} disabled={saving} />
      <button type="button" className="movie-world-save" onClick={() => void saveReference()} disabled={saving || !referenceName.trim()}><Save size={13} /> {t("movieBody.save")}</button></div>}{refs.length ? <div className="movie-world-reference-grid">{refs.map((reference) => <ReferenceCard key={reference.id} reference={reference} assets={data.assets} />)}</div> : <p className="movie-world-muted">{t("movieDeep.assetLibraryReuse")}</p>}</section><section className="movie-world-support-card"><div className="movie-world-card-head"><div><span className="movie-workspace-kicker">{t("movieBody.world.continuityDeskText")}</span><h4>{t("movieBody.world.factsLocksText")}</h4></div><ShieldCheck size={16} /></div><div className="movie-world-facts">{data.world.facts.map((fact) => <div key={fact.id}><span>{fact.scopeType} · {fact.factKey}</span><strong>{fact.factValue}</strong>{fact.notes && <small>{fact.notes}</small>}</div>)}{data.world.locks.map((lock) => <div className="movie-world-lock" key={lock.id}><span><LockKeyhole size={11} /> {lock.strength} lock · {lock.entityType}</span><strong>{lock.fieldName}</strong><small>{lock.lockedValue}{lock.reason ? ` · ${lock.reason}` : ""}</small></div>)}{!data.world.facts.length && !data.world.locks.length && <p className="movie-world-muted">{t("movieDeep.noContinuityFacts")}</p>}</div></section></div>
    {error && <div className="movie-workspace-error-inline"><XCircleIcon /> {error}</div>}
  </div>;
}

type PhotoSource = {
  source: Pick<WorldData, "workspaceId" | "projectId" | "assets">;
  rememberPhoto: (photo: MovieWorldAsset) => void;
};

function WorldReferenceField({ source, rememberPhoto, label, value, onChange, disabled, empty, propProjectId }: PhotoSource & {
  label: string; value: string; onChange: (id: string) => void; disabled: boolean; empty: string; propProjectId?: string;
}) {
  const selected = assetLabel(value, source.assets);
  return <div style={{ display: "grid", minWidth: 0, gap: 8 }}>
    <MoviePhotoPicker world={source} selected={selected} label={label} disabled={disabled}
      onPick={photo => { rememberPhoto(photo); onChange(photo.id); }} />
    {(source.assets.length > 0 || propProjectId || value) && <select style={{ minWidth: 0, width: "100%" }} aria-label={label} value={value}
      onChange={event => onChange(event.target.value)} disabled={disabled}>
      <option value="">{empty}</option>
      {source.assets.map(asset => <option key={asset.id} value={asset.id}>{asset.name} · {asset.assetType}</option>)}
      {propProjectId && <ProjectPhotoOptions key={propProjectId} projectId={propProjectId} />}
    </select>}
  </div>;
}

function WorldEditor({
  projectId, room, form, locations, source, rememberPhoto, onChange, onCancel, onSave, saving }: PhotoSource & { projectId: string; room: Room; form: FormState; locations: MovieLocation[]; onChange: (key: keyof FormState, value: string) => void; onCancel: () => void; onSave: () => void; saving: boolean }) {
  const { t } = useLocale();
  const type = room === "locations" ? "location" : room === "sets" ? "set" : "prop";
  return <div className="movie-world-editor"><div className="movie-world-inspector-head"><div><span className="movie-workspace-kicker">{type} editor</span><h4>{t("movieDeep.productionIdentity")}</h4></div><span className="movie-world-editor-badge"><ShieldCheck size={12} /> {t("movieDeep.lockedFacts")}</span></div><label><span>{t("movieDeep.name")}</span><input value={form.name} onChange={(event) => onChange("name", event.target.value)} placeholder={`${type} name`} /></label><label><span>{t("movieDeep.description")}</span><textarea value={form.description} onChange={(event) => onChange("description", event.target.value)} placeholder="What production needs to know" /></label>{room === "locations" && <label><span>{t("movieDeep.productionNotes")}</span><textarea value={form.visualContinuityNotes} onChange={(event) => onChange("visualContinuityNotes", event.target.value)} placeholder="Light, texture, geography, visual rules" /></label>}{room === "sets" && <><div className="movie-world-field-grid"><label><span>{t("movieDeep.environment")}</span><input value={form.environmentType} onChange={(event) => onChange("environmentType", event.target.value)} /></label><label><span>{t("movieDeep.locationRelationship")}</span><select value={form.movieLocationId} onChange={(event) => onChange("movieLocationId", event.target.value)}><option value="">{t("movieDeep.independentSet")}</option>{locations.map((location) => <option key={location.id} value={location.id}>{location.name}</option>)}</select></label><label><span>{t("movieDeep.timeOfDay")}</span><input value={form.timeOfDay} onChange={(event) => onChange("timeOfDay", event.target.value)} /></label><label><span>{t("movieDeep.weather")}</span><input value={form.weather} onChange={(event) => onChange("weather", event.target.value)} /></label></div><label><span>{t("movieDeep.visualDirection")}</span><textarea value={form.visualDescription} onChange={(event) => onChange("visualDescription", event.target.value)} /></label><label><span>{t("movieDeep.continuityNotes")}</span><textarea value={form.continuityNotes} onChange={(event) => onChange("continuityNotes", event.target.value)} /></label></>}{room === "props" && <><label><span>{t("movieDeep.usageContext")}</span><input value={form.category} onChange={(event) => onChange("category", event.target.value)} placeholder="Hero prop, set dressing, practical…" /></label><label><span>{t("movieDeep.continuityInformation")}</span><textarea value={form.continuityNotes} onChange={(event) => onChange("continuityNotes", event.target.value)} /></label></>}
    <div className="movie-world-geography-field">
      <span>{t("movieBody.world.referenceAsset")}</span>
      <WorldReferenceField source={source} rememberPhoto={rememberPhoto} value={form.referenceAssetId}
        label={t("movieBody.world.referenceAsset")} empty={t("movieBody.world.noReference")}
        propProjectId={room === "props" ? projectId : undefined}
        onChange={id => onChange("referenceAssetId", id)} disabled={saving} />
    </div>
    <div className="movie-world-editor-actions"><button type="button" className="movie-world-cancel" onClick={onCancel}>{t("movieBody.cancel")}</button><button type="button" className="movie-world-save" onClick={onSave} disabled={saving || !form.name.trim() || !form.description.trim()}><Save size={14} />{saving ? t("movieBody.loading") : t("movieBody.world.saveIdentity")}</button></div></div>;
}

function ProjectPhotoOptions({ projectId }: { projectId: string }) {
  const { t } = useLocale();
  const [photos, setPhotos] = useState<MovieProjectPhoto[] | null>(null);
  const [failed, setFailed] = useState(false);
  useEffect(() => {
    let active = true;
    void api.listMoviePropPhotos(projectId).then(
      (items) => { if (active) setPhotos(items); },
      () => { if (active) setFailed(true); },
    );
    return () => { active = false; };
  }, [projectId]);

  return <optgroup label={t("projects.filesTitle")}>
    {photos?.map((photo) => <option key={photo.id} value={`file:${photo.id}`}>{photo.name}</option>)}
    {photos === null && <option disabled>{t(failed ? "assets.loadError" : "movieBody.loading")}</option>}
  </optgroup>;
}

function VariationRail({
  set, onChange }: { set: MovieSet; onChange: (set: MovieSet) => void }) { const [adding, setAdding] = useState(false); const [name, setName] = useState(""); async function add() { if (!name.trim()) return; const variation = await api.addMovieSetVariation(set.id, { name: name.trim(), isDefault: set.variations.length === 0 }); onChange({ ...set, variations: [...set.variations, variation] }); setName(""); setAdding(false); } return <div className="movie-world-variations"><div className="movie-world-card-head"><div><span className="movie-workspace-kicker">Set states</span><h5>Variations</h5></div><button type="button" className="movie-world-inline-add" onClick={() => setAdding((value) => !value)}><Plus size={12} /> Add state</button></div>{adding && <div className="movie-world-inline-form"><input value={name} onChange={(event) => setName(event.target.value)} placeholder="Night / rain / aftermath" /><button type="button" onClick={() => void add()}><Check size={13} /></button></div>}{set.variations.length ? <div className="movie-world-variation-list">{set.variations.map((variation) => <div key={variation.id} className={variation.isDefault ? "is-default" : ""}><span>{variation.name}</span>{variation.isDefault && <em>Default</em>}<small>{[variation.timeOfDay, variation.weather, variation.lighting].filter(Boolean).join(" · ") || "State details not set"}</small></div>)}</div> : <p className="movie-world-muted">No states yet. Add a default variation when the set has a production look.</p>}</div>; }
function UsageRail({
  usages,
}: { usages: WorldData["usageDetails"] }) { return <div className="movie-world-usage"><div className="movie-world-card-head"><div><span className="movie-workspace-kicker">Scene / shot usage</span><h5>Where this record travels</h5></div><span>{usages.length} uses</span></div>{usages.length ? usages.map((usage) => <div className="movie-world-usage-row" key={usage.id}><span>{String(usage.sceneSequence).padStart(2, "0")}</span><div><strong>{usage.sceneTitle}</strong><small>{usage.shotSequence ? movieShotLabel({ sequence: usage.shotSequence, title: usage.shotTitle, description: usage.shotDescription ?? "" }, "Shot") : "Scene-wide"}{usage.role ? ` · ${usage.role}` : ""}</small></div></div>) : <p className="movie-world-muted">Not attached to a scene or shot yet.</p>}</div>; }

type GeographyDraft = { establishingReferenceAssetId: string; establishingReferenceNotes: string; wideThreeQuarterReferenceAssetId: string; wideThreeQuarterReferenceNotes: string; entrancesExits: string; windows: string; paths: string; majorObjects: string; lightSources: string; orientationAnchors: string };
const emptyGeographyDraft: GeographyDraft = { establishingReferenceAssetId: "", establishingReferenceNotes: "", wideThreeQuarterReferenceAssetId: "", wideThreeQuarterReferenceNotes: "", entrancesExits: "", windows: "", paths: "", majorObjects: "", lightSources: "", orientationAnchors: "" };
const joinEntry = (item: { label: string; description: string }) => `${item.label} | ${item.description}`;
const parseEntryLines = (value: string): MovieLocationGeographyEntry[] => value.split("\n").map((line) => line.trim()).filter(Boolean).map((line) => { const [label, ...description] = line.split("|"); return { label: label.trim(), description: description.join("|").trim() || label.trim() }; });
const parseOpeningLines = (value: string): MovieLocationGeographyOpening[] => parseEntryLines(value).map((item) => ({ label: item.label, kind: "opening", description: item.description }));
const parsePathLines = (value: string): MovieLocationGeographyPath[] => value.split("\n").map((line) => line.trim()).filter(Boolean).map((line) => { const [label, from, to, ...description] = line.split("|"); return { label: label?.trim() || "Path", from: from?.trim() || "Origin", to: to?.trim() || "Destination", description: description.join("|").trim() || "Spatial path" }; });
function geographyDraft(sheet: MovieLocationGeographySheet | null | undefined): GeographyDraft { return !sheet ? emptyGeographyDraft : { establishingReferenceAssetId: sheet.establishingReferenceAssetId ?? "", establishingReferenceNotes: sheet.establishingReferenceNotes ?? "", wideThreeQuarterReferenceAssetId: sheet.wideThreeQuarterReferenceAssetId ?? "", wideThreeQuarterReferenceNotes: sheet.wideThreeQuarterReferenceNotes ?? "", entrancesExits: sheet.entrancesExits.map(joinEntry).join("\n"), windows: sheet.windows.map(joinEntry).join("\n"), paths: sheet.paths.map((item) => `${item.label} | ${item.from} | ${item.to} | ${item.description}`).join("\n"), majorObjects: sheet.majorObjects.map(joinEntry).join("\n"), lightSources: sheet.lightSources.map(joinEntry).join("\n"), orientationAnchors: sheet.orientationAnchors.map(joinEntry).join("\n") }; }

function GeographySheetPanel({
  location,
  source, rememberPhoto,
  onSaved,
}: PhotoSource & {
  location: MovieLocation;
  onSaved: (sheet: MovieLocationGeographySheet) => void;
}) {
  const { locale, t } = useLocale();
  const worldT = (key: Parameters<typeof translateMovieWorld>[1], variables?: Record<string, string>) => translateMovieWorld(locale, key, variables);
  const [draft, setDraft] = useState<GeographyDraft>(() => geographyDraft(location.geographySheet));
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  const [variantName, setVariantName] = useState('');
  const [variantSaving, setVariantSaving] = useState(false);
  const sheet = location.geographySheet;
  function change(key: keyof GeographyDraft, value: string) { setDraft((current) => ({ ...current, [key]: value })); }
  async function save() {
    setSaving(true); setError('');
    try {
      // Unchanged lines may carry reference IDs and orientation details that
      // aren't represented by the plain text editor. Keep those on photo edits.
      const original = geographyDraft(sheet);
      const next = await api.upsertMovieLocationGeographySheet(location.id, {
        establishingReferenceAssetId: draft.establishingReferenceAssetId || null,
        establishingReferenceNotes: draft.establishingReferenceNotes || null,
        wideThreeQuarterReferenceAssetId: draft.wideThreeQuarterReferenceAssetId || null,
        wideThreeQuarterReferenceNotes: draft.wideThreeQuarterReferenceNotes || null,
        entrancesExits: sheet && draft.entrancesExits === original.entrancesExits ? sheet.entrancesExits : parseOpeningLines(draft.entrancesExits),
        windows: sheet && draft.windows === original.windows ? sheet.windows : parseOpeningLines(draft.windows),
        paths: sheet && draft.paths === original.paths ? sheet.paths : parsePathLines(draft.paths),
        majorObjects: sheet && draft.majorObjects === original.majorObjects ? sheet.majorObjects : parseEntryLines(draft.majorObjects),
        lightSources: sheet && draft.lightSources === original.lightSources ? sheet.lightSources : parseEntryLines(draft.lightSources),
        orientationAnchors: sheet && draft.orientationAnchors === original.orientationAnchors ? sheet.orientationAnchors : parseEntryLines(draft.orientationAnchors),
      });
      onSaved(next);
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : worldT('geography.saveError'));
    } finally { setSaving(false); }
  }
  async function approve() {
    setSaving(true); setError('');
    try { onSaved(await api.approveMovieLocationGeographySheet(location.id)); }
    catch (cause) { setError(cause instanceof Error ? cause.message : worldT('geography.approveError')); }
    finally { setSaving(false); }
  }
  async function addVariant() {
    if (!variantName.trim()) return;
    setVariantSaving(true); setError('');
    try {
      const variant = await api.addMovieLocationGeographyVariant(location.id, { name: variantName.trim() });
      const next = { ...(location.geographySheet ?? { ...emptyGeographyDraft }), variants: [...(location.geographySheet?.variants ?? []), variant] } as MovieLocationGeographySheet;
      onSaved(next); setVariantName('');
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : worldT('geography.variantError'));
    } finally { setVariantSaving(false); }
  }
  const approvedVariantCount = sheet?.variants.filter((item) => item.status === 'Approved').length ?? 0;
  return (
    <section className="movie-world-geography">
      <div className="movie-world-card-head"><div><span className="movie-workspace-kicker">{worldT('geography.title')}</span><h5>{worldT('geography.lockSpace')}</h5></div><span className={sheet?.status === 'Approved' ? 'movie-world-status is-approved' : 'movie-world-status'}>{sheet?.status ?? 'Draft'}</span></div>
      <p className="movie-world-muted">{worldT('geography.description')}</p>
      <div className="movie-world-geography-reference-grid">
        {([
          ["establishingReferenceAssetId", "establishingReferenceNotes", "geography.establishingReference", "geography.establishingPlaceholder"],
          ["wideThreeQuarterReferenceAssetId", "wideThreeQuarterReferenceNotes", "geography.wideSpatialReference", "geography.cameraPlaceholder"],
        ] as const).map(([assetKey, notesKey, title, placeholder]) => (
          <div className="movie-world-geography-field" key={assetKey}>
            <span><Compass size={11} /> {worldT(title)}</span>
            <WorldReferenceField source={source} rememberPhoto={rememberPhoto} value={draft[assetKey]}
              label={worldT(title)} empty={worldT("geography.noAssetSelected")}
              onChange={id => change(assetKey, id)} disabled={saving || sheet?.status === "Approved"} />
            <textarea aria-label={worldT(placeholder)} value={draft[notesKey]} onChange={event => change(notesKey, event.target.value)}
              placeholder={worldT(placeholder)} disabled={sheet?.status === "Approved"} />
          </div>
        ))}
      </div>
      <div className="movie-world-geography-grid">
        <GeographyField icon={<DoorOpen size={12} />} label={worldT('geography.entrancesExits')} value={draft.entrancesExits} onChange={(value) => change('entrancesExits', value)} placeholder={worldT('geography.frontDoor')} disabled={sheet?.status === 'Approved'} />
        <GeographyField icon={<ImageIcon size={12} />} label={worldT('geography.windows')} value={draft.windows} onChange={(value) => change('windows', value)} placeholder={worldT('geography.northWindow')} disabled={sheet?.status === 'Approved'} />
        <GeographyField icon={<Route size={12} />} label={worldT('geography.paths')} value={draft.paths} onChange={(value) => change('paths', value)} placeholder={worldT('geography.mainPath')} disabled={sheet?.status === 'Approved'} />
        <GeographyField icon={<Package size={12} />} label={worldT('geography.majorObjects')} value={draft.majorObjects} onChange={(value) => change('majorObjects', value)} placeholder={worldT('geography.table')} disabled={sheet?.status === 'Approved'} />
        <GeographyField icon={<Sun size={12} />} label={worldT('geography.lightSources')} value={draft.lightSources} onChange={(value) => change('lightSources', value)} placeholder={worldT('geography.windowLight')} disabled={sheet?.status === 'Approved'} />
        <GeographyField icon={<Compass size={12} />} label={worldT('geography.orientationAnchors')} value={draft.orientationAnchors} onChange={(value) => change('orientationAnchors', value)} placeholder={worldT('geography.northWall')} disabled={sheet?.status === 'Approved'} />
      </div>
      <div className="movie-world-geography-actions"><small>{sheet ? worldT('geography.guideRevision', { revision: String(sheet.guideRevisionNumber), continuity: sheet.continuitySnapshotHash ? worldT('geography.hashed') : worldT('geography.pending') }) : worldT('geography.notCaptured')}</small>{sheet?.status !== 'Approved' && <><button type="button" className="movie-world-save" onClick={() => void save()} disabled={saving}>{saving ? t('movieBody.loading') : <><Save size={13} /> {worldT('geography.saveSheet')}</>}</button>{sheet && <button type="button" className="movie-world-inline-add" onClick={() => void approve()} disabled={saving}><ShieldCheck size={13} /> {worldT('geography.approveSheet')}</button>}</>}</div>
      {sheet?.worldBibleJson && <details className="movie-world-bible"><summary>{worldT('geography.worldBibleCaptured')}</summary><small>{worldT('geography.worldBibleText')}</small></details>}
      <div className="movie-world-variants"><div className="movie-world-card-head"><div><span className="movie-workspace-kicker">{worldT('geography.approvedVariants')}</span><h5>{worldT('geography.controlledTime')}</h5></div><span>{worldT('geography.approvedCount', { count: String(approvedVariantCount) })}</span></div><div className="movie-world-inline-form"><input value={variantName} onChange={(event) => setVariantName(event.target.value)} placeholder={worldT('geography.variantPlaceholder')} disabled={!sheet} /><button type="button" onClick={() => void addVariant()} disabled={variantSaving || !sheet || !variantName.trim()}><Plus size={13} /></button></div>{sheet?.variants.length ? <div className="movie-world-variant-list">{sheet.variants.map((variant) => <div key={variant.id}><span>{variant.name}</span><em>{variant.status}</em>{variant.status !== 'Approved' && <button type="button" onClick={() => void api.approveMovieLocationGeographyVariant(variant.id).then((approved) => onSaved({ ...sheet, variants: sheet.variants.map((item) => item.id === approved.id ? approved : item) })).catch((cause) => setError(cause instanceof Error ? cause.message : worldT('geography.variantApproveError')))}>{worldT('geography.approve')}</button>}</div>)}</div> : <p className="movie-world-muted">{worldT('geography.saveForVariants')}</p>}</div>
      {error && <div className="movie-workspace-error-inline" role="alert">{error}</div>}
    </section>
  );
}
function GeographyField({
  icon, label, value, onChange, placeholder, disabled,
}: { icon: React.ReactNode; label: string; value: string; onChange: (value: string) => void; placeholder: string; disabled?: boolean }) {
  const { locale } = useLocale();
  return <label className="movie-world-geography-field"><span>{icon} {label}</span><textarea value={value} onChange={(event) => onChange(event.target.value)} placeholder={`${placeholder} ${translateMovieWorld(locale, 'geography.entryHint')}`} disabled={disabled} /></label>;
}
function Note({
  label, value }: { label: string; value?: string | null }) { const { t } = useLocale(); return <div><span>{label}</span><p>{value || t("movie.notSet")}</p></div>; }
function AssetChip({
  asset, showPhoto = false,
}: { asset: MovieWorldAsset; showPhoto?: boolean }) {
  return <div className="movie-world-asset-chip">
    {showPhoto && asset.canPreview && asset.assetType === "image"
      ? <Image unoptimized src={assetFileUrl(asset.id, true)} alt={asset.name} width={64} height={64} style={{ objectFit: "contain" }} />
      : <ImageIcon size={14} aria-hidden="true" />}
    <span><small>Reference asset</small><strong>{asset.name}</strong></span>
    <Link href={`/assets?assetId=${encodeURIComponent(asset.id)}`} aria-label={asset.name}><ArrowUpRight size={13} /></Link>
  </div>;
}
function ReferenceCard({
  reference, assets }: { reference: MovieWorldReference; assets: MovieWorldAsset[] }) { const asset = assetLabel(reference.assetId, assets); return <Link href={asset ? `/assets?assetId=${encodeURIComponent(asset.id)}` : "#"} className="movie-world-reference"><span className="movie-world-reference-mark">{asset?.canPreview && asset.assetType === "image"
    ? <Image unoptimized width={34} height={34} src={assetFileUrl(asset.id, true)} alt="" style={{ objectFit: "contain" }} />
    : <ImageIcon size={16} aria-hidden="true" />}</span><span><strong>{reference.name}</strong><small>{reference.kind}{asset ? ` · ${asset.name}` : " · No Asset linked"}</small></span><ArrowUpRight size={13} /></Link>; }
function XCircleIcon() { return <span className="movie-error-icon" aria-hidden="true">!</span>; }
