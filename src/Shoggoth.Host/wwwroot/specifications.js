// Stream large drafts through Blazor without raising the global SignalR message limit.
export function readText(element, limit) {
    // The stream must have a positive length even for an empty Markdown field.
    const data = new TextEncoder().encode(" " + element.value);
    if (data.length > limit + 1) throw new Error("Допустимо до 8 МиБ в UTF-8.");
    return data;
}

export function setText(element, value) {
    element.value = value;
}

export function download(value) {
    const anchor = document.createElement("a");
    anchor.href = URL.createObjectURL(new Blob([value], { type: "application/json" }));
    anchor.download = "specifications.json";
    anchor.click();
    setTimeout(() => URL.revokeObjectURL(anchor.href), 1000);
}
