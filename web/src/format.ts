// API 回傳 UTC，畫面顯示台灣時間
import type { AiAssessmentStatus, AlertDeliveryStatus, AlertRule, BatchSource, DefectType, ReviewStatus } from './api'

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

// 樣本夠多才顯示百分比；太少時後端不給比例（rate 是 null），只寫「幾片裡幾片」，免得 2/3 看起來像精確的 66.67%
export const formatSampleRate = ({ count, outOf, rate }: { count: number; outOf: number; rate: number | null }): string => {
  if (outOf === 0) return '—'
  return rate === null ? `${count} / ${outOf} 片` : `${formatPercent(rate)}（${count} / ${outOf}）`
}

// en-CA 的日期格式剛好是 yyyy-MM-dd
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

// AI 只會建議這兩種；「疑似」是提醒這是模型的看法
export const AI_VERDICT_LABELS: Record<'ConfirmedDefect' | 'FalseCall', string> = {
  ConfirmedDefect: '真不良',
  FalseCall: '疑似誤判',
}

export const AI_STATUS_LABELS: Record<AiAssessmentStatus, string> = {
  NotConfigured: '沒有設定視覺模型，沒有 AI 建議',
  Queued: 'AI 初判排隊中',
  Processing: 'AI 初判處理中',
  Succeeded: '已有 AI 建議',
  Failed: 'AI 初判失敗',
}

export const ALERT_RULE_LABELS: Record<AlertRule, string> = {
  LowActualYield: '實際良率過低',
  FalseCallRateSpike: '誤判率突然升高',
}

export const ALERT_DELIVERY_LABELS: Record<AlertDeliveryStatus, string> = {
  Pending: '等待送出／重試中',
  Delivered: '已送出',
  Failed: '送出失敗（已放棄）',
}

export const BATCH_SOURCE_LABELS: Record<BatchSource, string> = {
  Upload: '網頁上傳',
  Inbox: '自動匯入',
}

// 機台自動匯入的影像，上傳者是系統帳號 auto-import，不是真的人
const AUTO_IMPORT_UPLOADER = 'auto-import'

export const uploaderLabel = ({ uploadedBy, uploadedByName }: { uploadedBy: string; uploadedByName: string | null }): string =>
  uploadedBy === AUTO_IMPORT_UPLOADER ? '機台自動匯入' : (uploadedByName ?? uploadedBy)

export const DEFECT_LABELS: Record<DefectType, string> = {
  Scratch: '刮傷',
  Particle: '異物',
  Mura: '色不均',
  DeadPixel: '壞點',
  Other: '其他',
}
