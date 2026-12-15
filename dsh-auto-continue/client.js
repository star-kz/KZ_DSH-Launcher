/**
 * dsh-auto-continue — Client half.
 *
 * Features:
 *  1. Shadows the shipped `turn-error` chat renderer (keyed slot
 *     `conversation.chat.node`, key `turn-error`, priority -10 — the slot
 *     registry elects the LOWEST priority per key, so this wins over the
 *     shipped priority-0 entry without touching it) with a faithful banner
 *     replica plus a right-side retry button that sends `CONTINUE`.
 *  2. A checkbox row in `conversation.composer.dock` (below the composer):
 *     "报错断开后自动继续". While enabled, a turn that ENDS IN ERROR on a
 *     ROOT session (never a subagent session) automatically receives one
 *     `CONTINUE` prompt after a short delay.
 *
 * Error taxonomy (from the Host session log contract):
 *  - turn/end reason.kind === 'error'        -> real terminal failure (retry/auto-continue)
 *  - reason.kind === 'completed'             -> normal end (resets the loop guard)
 *  - reason.kind === 'aborted' (user/parent) -> user cancel (never touched)
 *  - 'max-tokens' / 'interrupted' / 'forked' -> not errors (never touched)
 *  - LlmFailure codes ACCOUNT_* / AUTH / QUOTA need user action: the banner
 *    still renders (with retry button), but auto-continue skips them.
 */
window.__ModuleLoader__.load({
  id: '@k-launcher/dsh-auto-continue',
  factory(require) {
    const React = require('react');
    const h = React.createElement;
    const { useEffect, useRef, useState, useSyncExternalStore } = React;

    // StateDot is a platform seed module; fall back to a plain dot when an
    // older DSH does not seed the primitives package.
    let StateDot = null;
    try {
      StateDot = require('@deepseek-ai/dsh-client-ui-primitives').StateDot ?? null;
    } catch {
      StateDot = null;
    }

    const CONTINUE_TEXT = 'CONTINUE';
    const STORAGE_KEY = 'dsh-auto-continue:enabled';

    const STR = {
      zh: {
        autoLabel: '报错断开后自动继续',
        autoHint: '本轮因报错中断时自动发送 CONTINUE（仅主会话，连续最多 {max} 次）',
        retry: '重试',
        retrying: '发送中…',
        retryTitle: '发送 CONTINUE 继续本轮对话',
        retryFailed: '发送失败，请稍后再试',
        exhausted: '已达自动继续上限，请手动重试',
      },
      en: {
        autoLabel: 'Auto-continue after errors',
        autoHint: 'Send CONTINUE automatically when a turn fails (root sessions only, at most {max} in a row)',
        retry: 'Retry',
        retrying: 'Sending…',
        retryTitle: 'Send CONTINUE to resume this turn',
        retryFailed: 'Send failed, try again later',
        exhausted: 'Auto-continue limit reached, retry manually',
      },
    };

    return {
      inject: ['slots'],
      apply(ctx, config) {
        const cfg = Object.assign(
          { defaultEnabled: true, maxAutoContinues: 3, autoDelayMs: 1200 },
          config && typeof config === 'object' ? config : {},
        );

        const slots = ctx.slots ?? ctx.get('slots');
        // Services are captured at apply() time; cordis get() returns undefined
        // while the providing fiber is not yet active, so resolve lazily on
        // every use — a one-time capture here would stay undefined forever on
        // slower boots and silently break every send.
        const sessionsOf = () => {
          try {
            return ctx.get('sessions');
          } catch {
            return undefined;
          }
        };
        const localeOf = () => {
          try {
            return ctx.get('locale');
          } catch {
            return undefined;
          }
        };
        const timerOf = () => {
          try {
            return ctx.get('timer');
          } catch {
            return undefined;
          }
        };
        if (!slots) return;

        /* ---------- tiny reactive plugin store (global toggle) ---------- */

        let enabled = cfg.defaultEnabled;
        try {
          const saved = window.localStorage.getItem(STORAGE_KEY);
          if (saved === '0' || saved === '1') enabled = saved === '1';
        } catch { /* storage unavailable: keep default */ }

        const storeListeners = new Set();
        const store = {
          isEnabled: () => enabled,
          subscribe(fn) {
            storeListeners.add(fn);
            return () => storeListeners.delete(fn);
          },
          // useSyncExternalStore needs a primitive snapshot.
          snapshot: () => (enabled ? 1 : 0),
          set(next) {
            enabled = !!next;
            try {
              window.localStorage.setItem(STORAGE_KEY, enabled ? '1' : '0');
            } catch { /* best effort */ }
            for (const fn of [...storeListeners]) fn();
          },
        };

        /* ---------- locale helper (own strings) ---------- */

        function localeId() {
          try {
            const locale = localeOf();
            const snap = locale?.getSnapshot?.() ?? locale?.getLocale?.();
            // LocaleSnapshot.active 才是当前语言 id（zh/en）；旧猜测字段 id/locale 不存在（会一直落空成英文长文案）
            return String(snap?.active ?? snap?.id ?? snap?.locale ?? '');
          } catch {
            return '';
          }
        }
        function pickStrings() {
          return /^zh/i.test(localeId()) ? STR.zh : STR.en;
        }
        function useStrings() {
          const id = useSyncExternalStore(
            (fn) => {
              const locale = localeOf();
              return locale?.subscribe ? locale.subscribe(fn) : () => {};
            },
            () => localeId(),
          );
          return /^zh/i.test(id) ? STR.zh : STR.en;
        }

        /* ---------- prompt sender ---------- */

        function getBinding(sessionId) {
          try {
            return sessionsOf()?.binding?.(sessionId) ?? null;
          } catch {
            return null;
          }
        }

        /** Send CONTINUE to one session. Resolves true when accepted. */
        function sendContinue(sessionId) {
          const binding = getBinding(sessionId);
          if (!binding) {
            console.warn('[dsh-auto-continue] no session binding for', sessionId, '(sessions service not ready?)');
            return Promise.resolve(false);
          }
          let snap;
          try {
            snap = binding.session.getSnapshot();
          } catch {
            return Promise.resolve(false);
          }
          if (!snap || snap.running || snap.removed) return Promise.resolve(false);
          return Promise.resolve(
            binding.session.prompt([{ type: 'text', text: CONTINUE_TEXT }], 'queue'),
          ).then(
            (result) => {
              if (!result || !result.ok)
                console.warn('[dsh-auto-continue] prompt rejected:', result?.error ?? result);
              return !!(result && result.ok);
            },
            (error) => {
              console.warn('[dsh-auto-continue] prompt threw:', error);
              return false;
            },
          );
        }

        const defer = (fn, ms) => {
          const timer = timerOf();
          if (timer?.timeout) {
            try {
              return timer.timeout(fn, ms);
            } catch { /* fall through to window timers */ }
          }
          const id = window.setTimeout(fn, ms);
          return () => window.clearTimeout(id);
        };

        /* ---------- auto-continue engine (per root session) ---------- */

        // sessionId -> { count, pendingSeq }
        const autoState = new Map();
        const record = (sessionId) => {
          let rec = autoState.get(sessionId);
          if (!rec) {
            rec = { count: 0, pendingSeq: null };
            autoState.set(sessionId, rec);
          }
          return rec;
        };
        const isAccountCode = (code) =>
          typeof code === 'string' &&
          (code.startsWith('ACCOUNT_') || code === 'AUTH' || code === 'QUOTA');

        /** Text of a user/message event, best effort across content shapes. */
        function userMessageText(data) {
          const content = data?.content;
          if (typeof content === 'string') return content;
          if (!Array.isArray(content)) return '';
          let text = '';
          for (const block of content) {
            if (block?.type === 'text' && typeof block.text === 'string') text += block.text;
          }
          return text;
        }

        function scheduleAutoContinue(sessionId, seq) {
          const rec = record(sessionId);
          if (rec.pendingSeq === seq) return;
          if (rec.count >= cfg.maxAutoContinues) {
            console.info('[dsh-auto-continue] exhausted (', rec.count, 'in a row) — manual retry needed');
            return;
          }
          rec.pendingSeq = seq;
          defer(() => {
            const current = autoState.get(sessionId);
            if (!current || current.pendingSeq !== seq) return;
            current.pendingSeq = null;
            if (!store.isEnabled()) return;
            void Promise.resolve(sendContinue(sessionId)).then((ok) => {
              if (ok) current.count += 1;
            });
          }, cfg.autoDelayMs);
        }

        /**
         * Watch the session's event window. Only `append` changes are live
         * events — the opening snapshot and reconnect rebaselines arrive as
         * `replace`, which must never trigger a send (otherwise reloading the
         * page on an old failed session would auto-continue it).
         */
        function watchSession(sessionId) {
          const binding = getBinding(sessionId);
          const source = binding?.eventSource;
          if (!source?.subscribe) return null;
          return source.subscribe(() => {
            let win;
            try {
              win = source.getSnapshot();
            } catch {
              return;
            }
            const change = win?.change;
            if (!change || change.kind !== 'append') return;
            for (const entry of change.entries ?? []) {
              if (entry?.type !== 'event') continue;
              const ev = entry.event;
              if (ev?.type === 'user/message') {
                // Real user input re-arms the loop guard — but our own
                // auto-sent CONTINUE is also a user/message and must not
                // reset it (that would defeat the loop protection).
                if (userMessageText(ev.data).trim() !== CONTINUE_TEXT) {
                  record(sessionId).count = 0;
                }
                continue;
              }
              if (ev?.type !== 'turn/end') continue;
              const reason = ev.data?.reason;
              if (reason?.kind === 'completed') {
                record(sessionId).count = 0;
                continue;
              }
              if (reason?.kind !== 'error') continue; // aborted/max-tokens/…: not failures
              const errCode = reason.error?.code;
              if (isAccountCode(errCode)) {
                console.info('[dsh-auto-continue] turn error skipped (needs user action):', errCode);
                continue;
              }
              if (!store.isEnabled()) {
                console.info('[dsh-auto-continue] turn error skipped (switch off):', errCode ?? '');
                continue;
              }
              // INVALID_REQUEST / TRANSPORT / 5xx 等一切非账户类失败都自动继续（含 400 invalid_parameter）
              console.info('[dsh-auto-continue] turn error, scheduling CONTINUE:', errCode ?? '(no code)');
              scheduleAutoContinue(sessionId, ev.seq);
            }
          });
        }

        /* ---------- shared visuals ---------- */

        const css = `
.dac-error-row{display:flex;align-items:flex-start;gap:8px;padding:6px 0;color:var(--dsw-alias-label-primary)}
.dac-error-dot{margin-top:5px;flex:none}
.dac-error-dot-fallback{display:inline-block;width:8px;height:8px;border-radius:50%;background:var(--dsw-alias-state-error-primary)}
.dac-error-copy{display:flex;flex-direction:column;gap:2px;flex:1;min-width:0}
.dac-error-title{color:var(--dsw-alias-state-error-primary);font-weight:600}
.dac-error-message{color:var(--dsw-alias-label-secondary);word-break:break-word}
.dac-error-code{flex:none;color:var(--dsw-alias-label-secondary);border:1px solid var(--dsw-alias-border-l1);border-radius:4px;padding:0 4px;font-size:11px;line-height:18px}
.dac-retry{flex:none;align-self:center;border:1px solid var(--dsw-alias-border-l2);background:var(--dsw-alias-bg-layer-1);color:var(--dsw-alias-label-primary);border-radius:6px;padding:2px 12px;font-size:12px;line-height:20px;cursor:pointer}
.dac-retry:hover:not(:disabled){border-color:var(--dsw-alias-brand-primary);color:var(--dsw-alias-brand-primary)}
.dac-retry:disabled{opacity:.5;cursor:default}
.dac-retry[data-failed]{border-color:var(--dsw-alias-state-error-primary);color:var(--dsw-alias-state-error-primary)}
.dac-dock{display:inline-flex;align-items:center;justify-content:center;width:22px;height:22px;flex:none;border-radius:6px;border:1px solid transparent;cursor:pointer;user-select:none;color:var(--dsw-alias-label-secondary);font-size:13px;line-height:1}
.dac-dock:hover{border-color:var(--dsw-alias-border-l2);color:var(--dsw-alias-label-primary)}
.dac-dock input{position:absolute;opacity:0;width:0;height:0;pointer-events:none}
.dac-dock[data-on]{color:var(--dsw-alias-brand-primary);border-color:var(--dsw-alias-brand-primary);background:var(--dsw-alias-bg-layer-1)}
`;
        const styleNode = document.createElement('style');
        styleNode.dataset.plugin = '@k-launcher/dsh-auto-continue';
        styleNode.textContent = css;
        document.head.appendChild(styleNode);
        ctx.effect?.(() => () => styleNode.remove(), 'dsh-auto-continue: styles');

        const dot = (className) =>
          StateDot
            ? h(StateDot, { state: 'error', className })
            : h('span', { className: `${className} dac-error-dot-fallback` });

        // Faithful copy of the shipped failureMessage() mapping (locale ns `chat`).
        function failureMessage(message, code, t) {
          if (code === 'ACCOUNT_SIGNED_OUT') return t('message.failure.accountSignedOut');
          if (code === 'ACCOUNT_SIGN_IN_REQUIRED') return t('message.failure.accountSignInRequired');
          if (code === 'QUOTA' || code === 'ACCOUNT_QUOTA') return t('message.failure.quota');
          return code === 'AUTH' ? t('message.failure.auth') : message;
        }

        /* ---------- 1) turn-error banner replica + retry button ---------- */

        function TurnErrorWithRetry(props) {
          const { node, t, sessionId, useSession } = props;
          const strings = useStrings();
          const [phase, setPhase] = useState('idle'); // idle | sending | failed
          const data = node?.data ?? {};
          const code = data.code;
          const title =
            code === 'ACCOUNT_SIGNED_OUT'
              ? t('message.accountStopped')
              : t('message.turnError');
          const message = failureMessage(String(data.message ?? ''), code, t);

          // useSession is always provided to session-scope slot entries.
          const running = useSession((s) => !!s?.running);
          const rec = autoState.get(sessionId);
          const exhausted = !!rec && rec.count >= cfg.maxAutoContinues;

          const onRetry = () => {
            if (phase === 'sending') return;
            setPhase('sending');
            void Promise.resolve(sendContinue(sessionId)).then((ok) => {
              setPhase(ok ? 'idle' : 'failed');
              if (ok) record(sessionId).count = 0;
            });
          };

          return h(
            'div',
            { className: 'dac-error-row', role: 'status' },
            dot('dac-error-dot'),
            h(
              'div',
              { className: 'dac-error-copy' },
              h('span', { className: 'dac-error-title' }, title),
              h('span', { className: 'dac-error-message' }, message),
              exhausted
                ? h('span', { className: 'dac-error-message' }, strings.exhausted)
                : null,
            ),
            code !== undefined
              ? h('code', { className: 'dac-error-code' }, String(code))
              : null,
            h(
              'button',
              {
                type: 'button',
                className: 'dac-retry',
                'data-failed': phase === 'failed' ? '' : undefined,
                disabled: phase === 'sending' || running,
                title: phase === 'failed' ? strings.retryFailed : strings.retryTitle,
                onClick: onRetry,
              },
              phase === 'sending' ? strings.retrying : strings.retry,
            ),
          );
        }

        /* ---------- 2) composer dock: checkbox + auto-continue engine ---------- */

        function AutoContinueDock(props) {
          const { sessionId, useSession } = props;
          const strings = useStrings();
          const checked = useSyncExternalStore(store.subscribe, store.snapshot);
          const subagent = useSession((s) => s?.subagent ?? null);
          const openState = useSession((s) => s?.openState ?? '');
          const isSubagent = subagent != null;

          useEffect(() => {
            if (isSubagent) return undefined; // 子 agent 会话：不自动继续
            // sessions 服务可能尚未激活（启动竞态）：懒解析 + 退避重试，直到挂上监听或放弃
            let dispose = watchSession(sessionId);
            let attempts = 0;
            let retryDispose = null;
            const retry = () => {
              if (dispose || attempts >= 8) return;
              attempts += 1;
              retryDispose = defer(() => {
                dispose = watchSession(sessionId) ?? null;
                retry();
              }, 1500);
            };
            retry();
            return () => {
              retryDispose?.();
              dispose?.();
            };
          }, [sessionId, isSubagent, openState]);

          if (isSubagent) return null; // 子 agent 不显示开关

          // 图标开关：只占 22px，说明文字收进悬浮 tooltip（dock 拥挤治理——方案 A）
          return h(
            'label',
            {
              className: 'dac-dock',
              'data-on': checked ? '' : undefined,
              role: 'checkbox',
              'aria-checked': !!checked,
              title: strings.autoLabel + '：' + strings.autoHint.replace('{max}', String(cfg.maxAutoContinues)),
            },
            h('input', {
              type: 'checkbox',
              tabIndex: -1,
              checked: !!checked,
              onChange: (event) => store.set(event.target.checked),
            }),
            h('span', { 'aria-hidden': 'true' }, '⟳'),
          );
        }

        /* ---------- registrations ---------- */

        // Checkbox row below the composer card. List slot: a fresh id is additive.
        slots.inject('conversation.composer.dock', () =>
          slots.register(
            { name: 'conversation.composer.dock', id: 'dsh-auto-continue', order: 10 },
            AutoContinueDock,
          ),
        );

        // Banner + retry button. Keyed slot shadowing: the registry elects the
        // LOWEST priority per key ("lowest renders"); the shipped entry sits at
        // the default 0, so any negative priority wins without modifying it.
        // If another plugin already shadowed the key at our priority, the
        // register call throws — step down and retry; if every attempt is
        // occupied, `shadowed` stays false and the additive turnTail row below
        // carries the retry button instead.
        let shadowed = false;
        slots.inject('conversation.chat.node', () => {
          for (const priority of [-10, -20, -40]) {
            try {
              const dispose = slots.register(
                { name: 'conversation.chat.node', key: 'turn-error', priority, locale: 'chat' },
                TurnErrorWithRetry,
              );
              shadowed = true;
              return dispose;
            } catch {
              // key occupied at this priority — try the next one
            }
          }
          return undefined;
        });

        // Fallback (or another plugin owns the key): additive turn-tail row that
        // only renders a retry button for turns closed by a real error.
        slots.inject('conversation.chat.turnTail', () =>
          slots.register(
            { name: 'conversation.chat.turnTail', id: 'dsh-auto-continue', order: 30 },
            function TurnTailRetry(props) {
              const strings = useStrings();
              const { turn, sessionId } = props;
              const [phase, setPhase] = useState('idle');
              const reason = turn?.end?.data?.reason;
              if (shadowed || reason?.kind !== 'error') return null;
              const onRetry = () => {
                if (phase === 'sending') return;
                setPhase('sending');
                void Promise.resolve(sendContinue(sessionId)).then((ok) =>
                  setPhase(ok ? 'idle' : 'failed'),
                );
              };
              return h(
                'button',
                {
                  type: 'button',
                  className: 'dac-retry',
                  disabled: phase === 'sending',
                  title: strings.retryTitle,
                  onClick: onRetry,
                },
                phase === 'sending' ? strings.retrying : strings.retry,
              );
            },
          ),
        );
      },
    };
  },
});
