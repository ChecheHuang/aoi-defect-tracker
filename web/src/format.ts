// 純函式：顯示用的格式轉換。API 一律回傳 UTC，畫面一律顯示台灣時間（spec §9）。
import type { DefectType, ReviewStatus } from './api'

const TAIPEI = 'Asia/Taipei'

const dateTimeFormatter = new Intl.DateTimeFormat('zh-TW', {
  timeZone: TAIPEI,
  year: 'numeric',
  month: '2-digit',
  day: '2-digit',
  hour: '2-digit',
  minute: '2-digit',
  second: '2-digit',
  hour12: false,
})

export const formatTaipei = (utcIso: string | null): string =>
  utcIso ? dateTimeFormatter.format(new Date(utcIso)) : '—'

export const formatPercent = (ratio: number | null): string =>
  ratio === null ? '—' : `${(ratio * 100).toFixed(2)}%`

/** 台灣今天的日期（yyyy-MM-dd），用 en-CA 是因為它的日期格式剛好是 ISO 形式 */
export const taipeiToday = (now: Date = new Date()): string =>
  new Intl.DateTimeFormat('en-CA', { timeZone: TAIPEI }).format(now)

export const addDays = ({ date, days }: { date: string; days: number }): string => {
  const d = new Date(`${date}T00:00:00Z`)
  d.setUTCDate(d.getUTCDate() + days)
  return d.toISOString().slice(0, 10)
}

export const REVIEW_LABELS: Record<ReviewStatus, string> = {
  NotRequired: '免複判',
  Pending: '待複判',
  ConfirmedDefect: '真不良',
  FalseCall: '誤判',
}

export const DEFECT_LABELS: Record<DefectType, string> = {
  Scratch: '刮傷',
  Particle: '異物',
  Mura: '色不均',
  DeadPixel: '壞點',
  Other: '其他',
}
