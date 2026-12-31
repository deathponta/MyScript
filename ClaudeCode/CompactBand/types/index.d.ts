export type PresetValue = 'none' | 'feature' | 'debug' | 'review'

declare module 'claude-code' {
  interface PluginState {
    'compact-band': { preset: string; focused: string; queued: boolean; running: boolean }
  }
}
