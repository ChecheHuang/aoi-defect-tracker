// Microsoft Entra ID 單一登入：用 MSAL（授權碼流程＋PKCE）在彈出視窗登入，拿 ID token 給後端換本系統的 token。
// 之後呼叫 API 用的是本系統的 token，不是 Entra 的 token。設定（client id、authority）每次從後端讀，不寫死在 build 裡
import type { IPublicClientApplication } from '@azure/msal-browser'
import { ApiError, getAuthConfig, getEntraNonce } from './api'

export interface EntraClientConfig { clientId: string; authority: string }

// 彈出視窗登入完會回到這個頁面，由它把結果轉交回主視窗（MSAL v5 的 redirect bridge）。
// Entra 應用程式註冊的 SPA Redirect URI 要登記一模一樣的網址
export const REDIRECT_PATH = '/redirect.html'

// 後端的 nonce 10 分鐘過期；先拿好的超過 5 分鐘就重拿，留時間給使用者在 Microsoft 的畫面登入
const NONCE_REUSE_LIMIT_MS = 5 * 60 * 1000

export type MicrosoftSignIn = () => Promise<string | null>

// 登出時要清 MSAL 的快取，所以留著同一個實例
let instance: IPublicClientApplication | null = null

// MSAL 只在登入頁、而且後端有啟用時才載入，沒用到的人不必下載
async function msalFor({ clientId, authority }: EntraClientConfig): Promise<IPublicClientApplication> {
  if (instance) return instance
  const { createStandardPublicClientApplication } = await import('@azure/msal-browser')
  instance = await createStandardPublicClientApplication({
    auth: { clientId, authority, redirectUri: `${window.location.origin}${REDIRECT_PATH}` },
    // MSAL 自己的快取跟本系統的登入狀態一樣放 sessionStorage：關掉分頁就沒了
    cache: { cacheLocation: 'sessionStorage' },
  })
  return instance
}

// 先拿起來放著的 nonce：失敗的話等按下按鈕 await 它時才把錯誤顯示出來；
// 先掛一個空的 catch 只是讓瀏覽器不要在沒人按按鈕時報「未處理的 Promise 錯誤」，錯誤本身沒有被吃掉
function fetchNonce() {
  const pending = getEntraNonce().then(({ nonce }) => ({ nonce, fetchedAt: Date.now() }))
  pending.catch(() => undefined)
  return pending
}

// 登入頁一打開就先建好 MSAL、先拿一個 nonce：按下按鈕時盡快開視窗，瀏覽器才不會把彈出視窗擋掉
export async function prepareMicrosoftSignIn(config: EntraClientConfig): Promise<MicrosoftSignIn> {
  const msal = await msalFor(config)
  const { BrowserAuthError, BrowserAuthErrorCodes } = await import('@azure/msal-browser')
  let next = fetchNonce()

  return async () => {
    const ready = await next
    const { nonce } = Date.now() - ready.fetchedAt > NONCE_REUSE_LIMIT_MS ? await fetchNonce() : ready
    // nonce 只能用一次：不管這次成不成功，下次都用新的
    next = fetchNonce()
    try {
      // nonce 由後端發：Entra 寫進 ID token，後端換 token 時比對並作廢，同一張 ID token 不能重放。
      // 每次都讓使用者選帳號：登出後換別人登入，不會直接沿用上一個 Microsoft 帳號
      const result = await msal.loginPopup({ scopes: ['openid', 'profile'], prompt: 'select_account', nonce })
      return result.idToken
    } catch (e) {
      // 使用者自己關掉視窗不算錯誤
      if (e instanceof BrowserAuthError && e.errorCode === BrowserAuthErrorCodes.userCancelled) return null
      if (e instanceof BrowserAuthError && e.errorCode === BrowserAuthErrorCodes.popupWindowError)
        throw new ApiError('瀏覽器擋住了登入視窗，請允許這個網站開啟彈出視窗後再試')
      throw e
    }
  }
}

// 登出時清掉 MSAL 在這個分頁留下的帳號與 token。重新整理過頁面的話實例已經不在，要先照後端設定重建一個
export async function clearMicrosoftCache(): Promise<void> {
  if (!instance) {
    const { entra } = await getAuthConfig()
    if (!entra.enabled) return
    await msalFor(entra)
  }
  await instance?.clearCache()
}
