// 登入狀態。放 sessionStorage：關掉分頁就登出，也不會跨分頁共用
import { computed, ref } from 'vue'

export type UserRole = 'Viewer' | 'Qa'

// signedInWithMicrosoft：登出時要不要清 MSAL 的快取（前端自己記的，後端的回應沒有這個欄位）
export interface Session { token: string; username: string; displayName: string; role: UserRole; signedInWithMicrosoft?: boolean }

const STORAGE_KEY = 'aoi-session'

const readStored = (): Session | null => {
  const raw = sessionStorage.getItem(STORAGE_KEY)
  return raw ? (JSON.parse(raw) as Session) : null
}

export const session = ref<Session | null>(readStored())

// 只決定畫面上要不要顯示匯入與複判；真正的權限檢查在後端
export const canImportAndReview = computed(() => session.value?.role === 'Qa')

export const ROLE_LABELS: Record<UserRole, string> = { Viewer: '檢視者', Qa: '品管人員' }

export const signIn = (next: Session) => {
  sessionStorage.setItem(STORAGE_KEY, JSON.stringify(next))
  session.value = next
}

export const signOut = () => {
  sessionStorage.removeItem(STORAGE_KEY)
  session.value = null
}
