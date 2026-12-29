import { useCallback, type KeyboardEvent as ReactKeyboardEvent, type MouseEvent as ReactMouseEvent } from 'react';
import type { WfKeyboardEvent, WfMouseEvent } from '@wfm/ui-core';

type Route<T> = (sender: HTMLElement, event: T) => void | Promise<void>;
type KeyboardRoutes = Readonly<Record<string, Route<WfKeyboardEvent>>>;
type MouseRoutes = Readonly<Record<string, Route<WfMouseEvent>>>;

export interface WfKeyboardManager {
  onKeyDown(event: ReactKeyboardEvent<HTMLElement>): void | Promise<void>;
  onKeyUp(event: ReactKeyboardEvent<HTMLElement>): void | Promise<void>;
  onKeyPress(event: ReactKeyboardEvent<HTMLElement>): void | Promise<void>;
}

export interface WfMouseEventManager {
  onMouseDown(event: ReactMouseEvent<HTMLElement>): void | Promise<void>;
  onMouseUp(event: ReactMouseEvent<HTMLElement>): void | Promise<void>;
  onMouseMove(event: ReactMouseEvent<HTMLElement>): void | Promise<void>;
  onClick(event: ReactMouseEvent<HTMLElement>): void | Promise<void>;
  onDoubleClick(event: ReactMouseEvent<HTMLElement>): void | Promise<void>;
}

/** A page-scoped keyboard router: React's bubbling root handlers dispatch by generated control id without per-control global listeners. */
export function useWfKeyboardManager(routes: KeyboardRoutes): WfKeyboardManager {
  const dispatch = useCallback((name: string, event: ReactKeyboardEvent<HTMLElement>) => {
    const sender = eventSender(event);
    const route = routes[`${sender.id}.${name}`];
    if (!route) return;
    const payload = keyboardPayload(event);
    const result = route(sender, payload);
    if (payload.handled) event.preventDefault();
    return result;
  }, [routes]);

  return {
    onKeyDown: event => dispatch('KeyDown', event),
    onKeyUp: event => dispatch('KeyUp', event),
    onKeyPress: event => dispatch('KeyPress', event)
  };
}

/** A page-scoped mouse router sharing the same bubbling-root pattern as the keyboard manager. */
export function useWfMouseEventManager(routes: MouseRoutes): WfMouseEventManager {
  const dispatch = useCallback((name: string, event: ReactMouseEvent<HTMLElement>) => {
    const sender = eventSender(event);
    const route = routes[`${sender.id}.${name}`];
    if (!route) return;
    return route(sender, mousePayload(event, sender));
  }, [routes]);

  return {
    onMouseDown: event => dispatch('MouseDown', event),
    onMouseUp: event => dispatch('MouseUp', event),
    onMouseMove: event => dispatch('MouseMove', event),
    onClick: event => dispatch('MouseClick', event),
    onDoubleClick: event => dispatch('DoubleClick', event)
  };
}

function eventSender(event: ReactKeyboardEvent<HTMLElement> | ReactMouseEvent<HTMLElement>): HTMLElement {
  const target = event.target;
  if (target instanceof Element) return target.closest<HTMLElement>('[id]') ?? event.currentTarget;
  return event.currentTarget;
}

function keyboardPayload(event: ReactKeyboardEvent<HTMLElement>): WfKeyboardEvent {
  const native = event.nativeEvent;
  return {
    key: native.key,
    code: native.code,
    keyCode: native.keyCode,
    charCode: native.charCode || (native.key.length === 1 ? native.key.charCodeAt(0) : 0),
    altKey: native.altKey,
    ctrlKey: native.ctrlKey,
    shiftKey: native.shiftKey,
    metaKey: native.metaKey,
    repeat: native.repeat,
    handled: false
  };
}

function mousePayload(event: ReactMouseEvent<HTMLElement>, sender: HTMLElement): WfMouseEvent {
  const native = event.nativeEvent;
  const button = native.button === 0 ? 1 : native.button === 2 ? 2 : native.button === 1 ? 3 : native.button + 1;
  const bounds = sender.getBoundingClientRect();
  const deltaX = native instanceof WheelEvent ? native.deltaX : 0;
  const deltaY = native instanceof WheelEvent ? native.deltaY : 0;
  return {
    button,
    buttons: native.buttons,
    x: native.clientX - bounds.left,
    y: native.clientY - bounds.top,
    clientX: native.clientX,
    clientY: native.clientY,
    screenX: native.screenX,
    screenY: native.screenY,
    clicks: native.detail,
    deltaX,
    deltaY,
    altKey: native.altKey,
    ctrlKey: native.ctrlKey,
    shiftKey: native.shiftKey,
    metaKey: native.metaKey
  };
}
