import type { EntraClientConfig } from './microsoft'
import { session, signOut, type Session } from './session'

export type AoiVerdict = 'Ok' | 'Ng'
export type DefectType = 'Scratch' | 'Particle' | 'Mura' | 'DeadPixel' | 'Other'
export type ReviewStatus = 'NotRequired' | 'Pending' | 'ConfirmedDefect' | 'FalseCall'
export type YieldGrouping = 'Day' | 'Machine'

export const DEFECT_TYPES: DefectType[] = ['Scratch', 'Particle', 'Mura', 'DeadPixel', 'Other']

export interface Machine { id: number; code: string; line: string }

export interface RowError { lineNumber: number; reason: string }

export interface ImportResult {
  batchId: number
  fileName: string
  totalRows: number
  accepted: number
  duplicates: number
  errors: RowError[]
}

// Upload：品管人員在網頁上傳；Inbox：機台丟進共用資料夾，由背景服務自動匯入
export type BatchSource = 'Upload' | 'Inbox'

export interface Batch { id: number; fileName: string; importedAtUtc: string; totalRows: number; acceptedRows: number; source: BatchSource }

export interface InspectionResult {
  id: number
  machineCode: string
  panelSerial: string
  inspectedAtUtc: string
  aoiVerdict: AoiVerdict
  defectType: DefectType | null
  reviewStatus: ReviewStatus
  reviewedBy: string | null
  reviewedByName: string | null
  reviewedAtUtc: string | null
  reviewNote: string | null
}

export interface ReviewEvent {
  fromStatus: ReviewStatus
  toStatus: ReviewStatus
  reviewedBy: string
  reviewedByName: string | null
  reviewedAtUtc: string
  note: string | null
}

// Queued：排隊等背景 worker；Processing：worker 正在等模型
export type AiAssessmentStatus = 'NotConfigured' | 'Queued' | 'Processing' | 'Succeeded' | 'Failed'

// 視覺模型的初判建議。只是參考：不會改變複判狀態
export interface AiSuggestion {
  status: AiAssessmentStatus
  verdict: 'ConfirmedDefect' | 'FalseCall' | null
  defectType: DefectType | null
  confidence: number | null
  reason: string | null
  model: string | null
  error: string | null
  assessedAtUtc: string | null
  // 這一次初判的時間點（排隊或被 worker 取走）；處理中太久就當成中斷，可以重試
  requestedAtUtc: string | null
  // 查詢當下（伺服器時間）能不能重新初判；不用瀏覽器的時鐘自己算
  canReassess: boolean
}

export interface DefectImage {
  id: number
  resultId: number
  contentType: string
  sizeBytes: number
  sha256: string
  uploadedBy: string
  uploadedByName: string | null
  uploadedAtUtc: string
  ai: AiSuggestion
}

export interface AiAgreementSummary {
  compared: number
  agreed: number
  agreementRate: number | null
  aiDefectHumanFalseCall: number
  aiFalseCallHumanDefect: number
}

// 分母少於 minSampleForRate 片時 rate 是 null：樣本太少，畫面只顯示片數，不顯示百分比
export interface SampleRate { count: number; outOf: number; rate: number | null; isSmallSample: boolean }

export interface ConfusionMatrix {
  aiDefectHumanDefect: number
  aiDefectHumanFalseCall: number
  aiFalseCallHumanDefect: number
  aiFalseCallHumanFalseCall: number
  total: number
  agreed: number
}

export interface DefectTypeEvaluation {
  aoiDefectType: DefectType | null
  matrix: ConfusionMatrix
  agreement: SampleRate
  // AI 與人都判真不良時，AI 猜的缺陷類型跟 AOI 機台一樣的片數
  defectTypeMatch: SampleRate
}

export interface ThresholdEvaluation { minConfidence: number; coverage: SampleRate; agreement: SampleRate }

export interface AiEvaluationReport {
  panels: number
  overall: ConfusionMatrix
  agreement: SampleRate
  byDefectType: DefectTypeEvaluation[]
  thresholds: ThresholdEvaluation[]
  minSampleForRate: number
}

export type AlertRule = 'LowActualYield' | 'FalseCallRateSpike'
export type AlertDeliveryStatus = 'Pending' | 'Delivered' | 'Failed'

export interface YieldAlert {
  id: number
  rule: AlertRule
  machineCode: string
  taiwanDate: string
  observed: number
  threshold: number
  sampleSize: number
  message: string
  createdAtUtc: string
  deliveryStatus: AlertDeliveryStatus
  attempts: number
  lastError: string | null
  deliveredAtUtc: string | null
}

// enabled：有沒有設定 webhook；沒設定時不評估也不記錄告警
export interface AlertList { enabled: boolean; items: YieldAlert[] }

export interface Paged<T> { items: T[]; total: number; page: number; pageSize: number }

export interface YieldSummary {
  group: string
  total: number
  aoiOk: number
  aoiNg: number
  pending: number
  confirmedDefect: number
  falseCall: number
  aoiYield: number
  actualYield: number
  falseCallRate: number | null
}

export interface DefectCount { defectType: DefectType; count: number }

export interface ResultQuery {
  from: string
  to: string
  machine?: string
  verdict?: AoiVerdict
  defectType?: DefectType
  reviewStatus?: ReviewStatus
  page?: number
  pageSize?: number
}

export class ApiError extends Error {
  readonly status?: number

  constructor(message: string, status?: number) {
    super(message)
    this.status = status
  }
}

const toQueryString = (params: object): string =>
  new URLSearchParams(
    Object.entries(params)
      .filter(([, value]) => value !== undefined && value !== '')
      .map(([key, value]) => [key, String(value)]),
  ).toString()

const HTTP_UNAUTHORIZED = 401
const HTTP_FORBIDDEN = 403

// 每個請求都帶上登入的 token。後端錯誤是 Problem Details，title 就是要給使用者看的訊息
async function send(path: string, init?: RequestInit): Promise<Response> {
  const token = session.value?.token
  const response = await fetch(path, {
    ...init,
    headers: { ...init?.headers, ...(token ? { Authorization: `Bearer ${token}` } : {}) },
  })
  if (response.ok) return response

  // 帶著 token 還被拒絕，代表 token 過期或失效：回到登入畫面
  if (response.status === HTTP_UNAUTHORIZED && token) {
    signOut()
    throw new ApiError('登入已過期，請重新登入')
  }
  if (response.status === HTTP_FORBIDDEN) throw new ApiError('這個帳號沒有權限執行這個操作')
  const problem = await response.json().catch(() => null)
  throw new ApiError(problem?.title ?? `請求失敗（${response.status}）`, response.status)
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const response = await send(path, init)
  return response.status === 204 ? (undefined as T) : response.json()
}

export const login = ({ username, password }: { username: string; password: string }) =>
  request<Session>('/api/auth/login', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username, password }),
  })

// 後端沒設定 Entra 時 enabled 是 false，登入頁不顯示 Microsoft 登入
export type EntraConfig = ({ enabled: true } & EntraClientConfig) | { enabled: false }

export const getAuthConfig = () => request<{ entra: EntraConfig }>('/api/auth/config')

// 一次性的 nonce：交給 MSAL 帶去 Entra，後端換 token 時比對並作廢
export const getEntraNonce = () => request<{ nonce: string }>('/api/auth/entra/nonce', { method: 'POST' })

// 用 Entra 的 ID token 換本系統的 token；回來的格式跟帳號密碼登入一樣
export const loginWithEntra = (idToken: string) =>
  request<Session>('/api/auth/entra', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ idToken }),
  })

export const getMachines = () => request<Machine[]>('/api/machines')

export const getBatches = () => request<Batch[]>('/api/batches')

export function importCsv(file: File): Promise<ImportResult> {
  const form = new FormData()
  form.append('file', file)
  return request('/api/batches', { method: 'POST', body: form })
}

export const queryResults = (query: ResultQuery) =>
  request<Paged<InspectionResult>>(`/api/results?${toQueryString(query)}`)

// seenStatus：送出時畫面上顯示的狀態。別人在這段時間判過的話後端回 409，不會蓋掉對方的判斷
export const reviewResult = ({ id, status, seenStatus, note }: { id: number; status: 'ConfirmedDefect' | 'FalseCall'; seenStatus: ReviewStatus; note?: string }) =>
  request<void>(`/api/results/${id}/review`, {
    method: 'PATCH',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ status, seenStatus, note }),
  })

export const getReviews = (id: number) => request<ReviewEvent[]>(`/api/results/${id}/reviews`)

export const getImages = (resultId: number) => request<DefectImage[]>(`/api/results/${resultId}/images`)

// 存好就回應，AI 初判在背景排隊；回傳時通常是「排隊中」，之後重抓清單看結果
export function uploadImage({ resultId, file }: { resultId: number; file: File }): Promise<DefectImage> {
  const form = new FormData()
  form.append('file', file)
  return request(`/api/results/${resultId}/images`, { method: 'POST', body: form })
}

// 重新排進 AI 初判的佇列，回傳排隊後的狀態（202）
export const reassessImage = (imageId: number) =>
  request<DefectImage>(`/api/images/${imageId}/assessment`, { method: 'POST' })

// <img src> 不會帶 Authorization，所以先用 fetch 帶 token 抓回來，轉成 blob URL 給 img 用；用完要 revoke
export async function fetchImageUrl(imageId: number): Promise<string> {
  const response = await send(`/api/images/${imageId}/content`)
  return URL.createObjectURL(await response.blob())
}

export const getAiAgreement = ({ from, to }: { from: string; to: string }) =>
  request<AiAgreementSummary>(`/api/reports/ai-agreement?${toQueryString({ from, to })}`)

export const getAiEvaluation = ({ from, to }: { from: string; to: string }) =>
  request<AiEvaluationReport>(`/api/reports/ai-evaluation?${toQueryString({ from, to })}`)

export const getAlerts = () => request<AlertList>('/api/alerts?limit=20')

export const getYield = ({ from, to, groupBy }: { from: string; to: string; groupBy: YieldGrouping }) =>
  request<YieldSummary[]>(`/api/reports/yield?${toQueryString({ from, to, groupBy })}`)

export const getDefects = ({ from, to }: { from: string; to: string }) =>
  request<DefectCount[]>(`/api/reports/defects?${toQueryString({ from, to })}`)

// 連結（<a href>）不會帶 Authorization，所以改成用 fetch 抓回來再交給瀏覽器下載
export async function downloadExcel({ from, to }: { from: string; to: string }): Promise<void> {
  const response = await send(`/api/reports/yield.xlsx?${toQueryString({ from, to })}`)
  const url = URL.createObjectURL(await response.blob())
  const link = Object.assign(document.createElement('a'), {
    href: url,
    download: `aoi-yield-${from.replaceAll('-', '')}-${to.replaceAll('-', '')}.xlsx`,
  })
  link.click()
  URL.revokeObjectURL(url)
}
