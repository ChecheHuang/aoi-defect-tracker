// 彈出視窗登入完回到這一頁：把授權回應轉交給開啟它的主視窗，由主視窗的 MSAL 換 token。
// 這一頁不載入 Vue 應用程式，網址裡的授權碼不會被路由改掉或留在畫面上
import { broadcastResponseToMainFrame } from '@azure/msal-browser/redirect-bridge'

broadcastResponseToMainFrame().catch((error: unknown) => {
  console.error('無法把登入結果交回主視窗', error)
  document.body.textContent = '登入失敗，請關閉這個視窗後重試'
})
