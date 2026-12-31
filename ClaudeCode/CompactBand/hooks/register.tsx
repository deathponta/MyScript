import { atom, read, update } from 'claude-code'
import type { EngineInterface, Register } from 'claude-code'

import type { PresetValue } from '../types'

type PresetRow = {
  value: PresetValue
  name: string
  title: string
  hint: string
  args: string
}

const PRESETS = [
  {
    value: 'none',
    name: '[none]',
    title: '',
    hint: '引数なしで /compact を走らせる',
    args: '',
  },
  {
    value: 'feature',
    name: '実装',
    title: '実装・機能開発中',
    hint: '差分・仕様・未完のTODOだけ残す',
    args: '変更したファイル一覧、確定した仕様・設計判断、未完のTODOのみを残し、過去の試行錯誤やコマンド出力ログは削除して',
  },
  {
    value: 'debug',
    name: 'デバッグ',
    title: 'デバッグ・エラー調査中',
    hint: '原因・失敗した試行・次の仮説だけ残す',
    args: '発生しているエラーの根本原因、試して失敗したアプローチ、次に検証すべき仮説のみを残し、長いスタックトレースや成功済みの確認ログは省略して',
  },
  {
    value: 'review',
    name: 'レビュー',
    title: 'リファクタリング・コードレビュー中',
    hint: '規約・修正対象・未対応の指摘だけ残す',
    args: 'コーディング規約の制約、修正対象ファイル、残っている指摘事項のみを保持し、すでに修正完了した箇所の詳細は要約して',
  },
] as const satisfies readonly PresetRow[]

const PICK = 'preset-'
const CHOSEN = '#c6613f'

const preset = atom({ plugin: 'compact-band', key: 'preset' } as const, 'none')
const focused = atom({ plugin: 'compact-band', key: 'focused' } as const, '')
const queued = atom({ plugin: 'compact-band', key: 'queued' } as const, false)
const running = atom({ plugin: 'compact-band', key: 'running' } as const, false)

const presetOf = (value: string) => PRESETS.find(one => one.value === value) ?? PRESETS[0]

const revealOf = (one: PresetRow) => (one.title ? `${one.title}: ${one.hint}` : one.hint)

// Button に disabled は無い。Cued の間は、押しても何も起きない handler を渡す。
const ignore = () => {}

async function hold($: EngineInterface) {
  try {
    await update($, queued, () => true)
    await update($, running, () => true)
  } catch (err) {
    $.ui.toast(`待ち印を立てられない: ${String(err)}`)
  }
}

async function release($: EngineInterface) {
  try {
    await update($, running, () => false)
    await update($, queued, () => false)
  } catch (err) {
    $.ui.toast(`待ち印を戻せない: ${String(err)}`)
  }
}

export const register: Register = on => {
  // $.state は reload を跨ぐ。起動の度に空にして、待ち印が残らんようにする。
  on('session.start', async ($, e, next) => {
    await release($)
    return next(e)
  })

  // 手で打った /compact はここを通る。ボタンから出した run は自分の hook には
  // 届かないので、そちらは press の finally が印を戻す。
  on('command.run', { command: 'compact' }, async ($, e, next) => {
    await hold($)

    try {
      return await next(e)
    } finally {
      await release($)
    }
  })

  // 帯は props が変わるか合図を受けた時しか描き直されない。放っておくと % が古いまま
  // 残るので、使用量が動く所(main の応答ごと、turn の終わり、圧縮の終わり)で合図する。
  on('turn.step', async function* ($, e, next) {
    // 前の応答とその後の tool の結果は、次の request の時点で使用量に載っている。
    if (e.agentId === undefined) {
      $.ui.invalidate('ui.render')
    }

    const result = yield* next(e)

    if (e.agentId === undefined) {
      $.ui.invalidate('ui.render')
    }

    return result
  })

  on('session.measure', async ($, e, next) => {
    const answered = await next(e)
    $.ui.invalidate('ui.render')
    return answered
  })

  // press の await が engine に捨てられると finally が走らない。圧縮そのものの
  // 終わりでも印を戻す。auto と precompute は待っている run とは別物なので触らん。
  on('session.compact', async ($, e, next) => {
    if (e.agentId !== undefined || (e.trigger !== 'manual' && e.trigger !== 'plugin')) {
      const answered = await next(e)

      if (e.agentId === undefined && e.trigger === 'auto') {
        $.ui.invalidate('ui.render')
      }

      return answered
    }

    await hold($)

    try {
      return await next(e)
    } finally {
      await release($)
    }
  })

  // 圧縮の中断で上の finally が捨てられた時の戻し口。main の turn が始まったなら
  // 圧縮はもう走っていない。まだ queue で待っている分(running が false)は触らん。
  on('turn.start', async ($, e, next) => {
    if (e.agentId === undefined && (await read($, running))) {
      await release($)
    }

    return next(e)
  })

  // Stop を押すと、待っている run は engine に断られる。
  on('turn.complete', async ($, e, next) => {
    const answered = await next(e)

    if (e.agentId === undefined && e.isAborted) {
      await release($)
    }

    return answered
  })

  on(
    'ui.focus',
    ($, e, next) => {
      const ring = e.element?.startsWith(PICK) ? e.element : ''
      update($, focused, () => ring).catch(err =>
        $.ui.toast(`focused が書けない: ${String(err)}`),
      )

      return next(e)
    },
  ).catch(($, e, next) => (next.called ? next(e) : {}))

  on('ui.render', { component: 'AbovePrompt' }, async ($, e, next) => {
    if (e.props.hasSurvey) {
      return next(e)
    }

    const { Box, Button, Text } = $.ui.resolve(e)
    // 使用率が読めなくても圧縮はできる。帯ごと消さず「計測前」で描く。
    // summary は手元の見積もりだけで、API へは何も送らない。
    const usage = await $.session.usage({ breakdown: 'summary' }).catch(() => undefined)
    // context.percent の分母はモデルの window だ。/autocompact で窓を狭めると標準の
    // 表示とずれるので、圧縮用の窓で割った breakdown の値を出す。
    // context.percent が無いのは最初の応答の前と圧縮直後だ。0% と書かず「計測前」にする。
    const window = usage?.context.percent === undefined ? undefined : usage.context.breakdown
    const percent = window && Math.round(window.percentage)
    // 自動圧縮が走る量の 9 割で警告する。自動圧縮が切ってあれば窓の 85%。
    const warnAt = window && (window.autoCompactThreshold !== undefined
      ? window.autoCompactThreshold * 0.9
      : window.rawMaxTokens * 0.85)
    const nearlyFull = window !== undefined && warnAt !== undefined && window.totalTokens >= warnAt
    const chosen = presetOf(await read($, preset))
    const ring = await read($, focused)
    const waiting = await read($, queued)

    // 待ち印は押した時に必ず立てる。確認と書き込みを 1 回の update で済ませるので、
    // 連打しても通るのは 1 本だけだ。
    const compact = async () => {
      let isFirst = false

      try {
        await update($, queued, was => {
          isFirst = !was
          return true
        })
      } catch (err) {
        $.ui.toast(`待ち印を立てられない: ${String(err)}`)
        return
      }

      if (!isFirst) {
        $.ui.toast('compact は受付済み。終わるまで押せない')
        return
      }

      try {
        await $.command.run(chosen.args ? { command: 'compact', args: chosen.args } : { command: 'compact' })
      } catch (err) {
        $.ui.toast(`compact が断った: ${String(err)}`)
      } finally {
        await release($)
      }
    }

    const pick = (value: string) => () =>
      update($, preset, () => value).catch(err => $.ui.toast(`preset が書けない: ${String(err)}`))

    // hint は 1 行だけ。ring の乗る preset が最優先、無ければ選ばれた preset。
    // 行を殖やすと操作行が押し下げられ、ring の坐る位置が動く。
    const hinted = PRESETS.find(one => ring === `${PICK}${one.value}`) ?? chosen

    // JSX の child へ置いた `//` はコメントちゃう — 文字列として描かれる。
    // コメントは JS 側に置け。test の `no comment string is ever drawn` が握ってある。
    return (
      <Box flexDirection="column" gap="xs">
        <Box key="hint">
          <Text dimColor>{revealOf(hinted)}</Text>
        </Box>
        <Box key="controls" gap="sm">
          <Text dimColor>context</Text>
          {percent === undefined ? (
            <Text dimColor>計測前</Text>
          ) : (
            <Text color={nearlyFull ? 'warning' : 'success'}>{percent}%</Text>
          )}
          <Text dimColor>preset</Text>
          {PRESETS.map(one => {
            const lit = one.value === chosen.value
            // Button 自身に color の prop は無い。塗れる口は Text child だけだ。
            // JSX の child へコメントを書くと、それは文字列として描かれる。
            return (
              <Button
                key={`${PICK}${one.value}`}
                variant="secondary"
                dimColor={!lit}
                onPress={pick(one.value)}
              >
                <Text color={lit ? CHOSEN : undefined}>{one.name}</Text>
              </Button>
            )
          })}
          <Box key="grow" flexDirection="column" flexGrow={1}>
            <Button
              key="compact"
              label={waiting ? 'Cued' : 'Compact'}
              variant={waiting ? 'secondary' : 'primary'}
              dimColor={waiting}
              onPress={waiting ? ignore : compact}
            />
          </Box>
        </Box>
      </Box>
    )
  })
}
