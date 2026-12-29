/** Browser-equivalent data passed to translated WinForms keyboard handlers. `handled` maps to preventing the browser default. */
export interface WfKeyboardEvent {
  key: string;
  code: string;
  keyCode: number;
  charCode: number;
  altKey: boolean;
  ctrlKey: boolean;
  shiftKey: boolean;
  metaKey: boolean;
  repeat: boolean;
  handled: boolean;
}

/** Browser-equivalent data passed to translated WinForms mouse handlers. Button values follow MouseButtons (Left=1, Right=2, Middle=3). */
export interface WfMouseEvent {
  button: number;
  buttons: number;
  x: number;
  y: number;
  clientX: number;
  clientY: number;
  screenX: number;
  screenY: number;
  clicks: number;
  deltaX: number;
  deltaY: number;
  altKey: boolean;
  ctrlKey: boolean;
  shiftKey: boolean;
  metaKey: boolean;
}
