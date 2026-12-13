import type { Project, ProjectList } from "./api";

// Search hits contain only a name and code. A click must resolve current phase
// access on the service before this pane can offer any save action.
export function projectPicker(root: Document) {
  const get = (id: string) => root.getElementById(id)!;
  const section = get("suggestions");
  const matches = get("matches");
  const choices = get("choices");
  const phases = get("phases");

  function clear() {
    section.hidden = true;
    get("selection").hidden = true;
    get("project").textContent = "";
    matches.replaceChildren();
    choices.replaceChildren();
    phases.replaceChildren();
  }
  function button(action: () => void) {
    const btn = root.createElement("button");
    btn.type = "button";
    btn.onclick = action;
    return btn;
  }
  function codes(numbers: string[], select: (code: string) => void) {
    for (const code of numbers) {
      const btn = button(() => select(code));
      btn.textContent = code;
      choices.append(btn);
    }
  }
  function list(result: ProjectList, recent: boolean, select: (code: string) => void) {
    for (const item of result.items) {
      const btn = button(() => select(item.code));
      const code = root.createElement("strong");
      code.textContent = item.code;
      const title = item.name.replace(/^P\d{2}_\d{4}[ _-]*/i, "");
      btn.append(code);
      if (title) {
        const name = root.createElement("span");
        name.textContent = title;
        btn.append(name);
      }
      matches.append(btn);
    }
    get("suggestions-title").textContent = recent ? "Sist brukte prosjekter" :
      result.hasMore ? "Velg prosjekt" : "Velg prosjekt · " + result.items.length + " treff";
    get("refine").hidden = !result.hasMore;
    section.hidden = false;
  }
  function project(value: Project, save: (phase: string) => void) {
    get("project").textContent = value.name;
    for (const phase of value.phases) {
      const btn = button(() => save(phase.id));
      btn.append((get("folder") as HTMLTemplateElement).content.cloneNode(true), root.createTextNode(phase.name));
      phases.append(btn);
    }
    get("selection").hidden = false;
  }
  return { clear, codes, list, project };
}
