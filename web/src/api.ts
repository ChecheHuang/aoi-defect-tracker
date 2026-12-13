// 後端 API 的型別與呼叫函式。所有 I/O 集中在這個模組，畫面元件只呼叫這裡的函式。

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

export interface Batch { id: number; fileName: string; importedAtUtc: string; totalRows: number; acceptedRows: number }

export interface InspectionResult {
  id: number
  machineCode: string
  panelSerial: string
  inspectedAtUtc: string
  aoiVerdict: AoiVerdict
  defectType: DefectType | null
  reviewStatus: ReviewStatus
  reviewedBy: string | null
  reviewedAtUtc: string | null
  reviewNote: string | null
}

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

export class ApiError extends Error {}

const toQueryString = (params: object): string =>
  new URLSearchParams(
    Object.entries(params)
      .filter(([, value]) => value !== undefined && value !== '')
      .map(([key, value]) => [key, String(value)]),
  ).toString()

// 後端錯誤一律是 RFC 7807 Problem Details，取 title 當訊息
async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const response = await fetch(path, init)
  if (!response.ok) {
    const problem = await response.json().catch(() => null)
    throw new ApiError(problem?.title ?? `請求失敗（${response.status}）`)
  }
  return response.status === 204 ? (undefined as T) : response.json()
}

export const getMachines = () => request<Machine[]>('/api/machines')

export const getBatches = () => request<Batch[]>('/api/batches')

export function importCsv(file: File): Promise<ImportResult> {
  const form = new FormData()
  form.append('file', file)
  return request('/api/batches', { method: 'POST', body: form })
}

export const queryResults = (query: ResultQuery) =>
  request<Paged<InspectionResult>>(`/api/results?${toQueryString(query)}`)

export const reviewResult = ({ id, status, reviewedBy, note }: { id: number; status: 'ConfirmedDefect' | 'FalseCall'; reviewedBy: string; note?: string }) =>
  request<void>(`/api/results/${id}/review`, {
    method: 'PATCH',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ status, reviewedBy, note }),
  })

export const getYield = ({ from, to, groupBy }: { from: string; to: string; groupBy: YieldGrouping }) =>
  request<YieldSummary[]>(`/api/reports/yield?${toQueryString({ from, to, groupBy })}`)

export const getDefects = ({ from, to }: { from: string; to: string }) =>
  request<DefectCount[]>(`/api/reports/defects?${toQueryString({ from, to })}`)

export const excelUrl = ({ from, to }: { from: string; to: string }) =>
  `/api/reports/yield.xlsx?${toQueryString({ from, to })}`
