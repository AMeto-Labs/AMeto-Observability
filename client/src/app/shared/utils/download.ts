/** Saves `blob` as a file named `name`, as a click on a link to it would. */
export function downloadBlob(blob: Blob, name: string): void {
  const url  = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href     = url;
  link.download = name;
  link.click();
  setTimeout(() => URL.revokeObjectURL(url), 0);
}
