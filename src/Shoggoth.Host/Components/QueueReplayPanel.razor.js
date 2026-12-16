export function readScenario(editor) {
    return new TextEncoder().encode(editor.value || ' ');
}
