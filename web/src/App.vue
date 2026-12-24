<script setup lang="ts">
import { RouterLink, RouterView } from 'vue-router'
import { clearMicrosoftCache } from './microsoft'
import { canImportAndReview, ROLE_LABELS, session, signOut } from './session'
import LoginView from './views/LoginView.vue'

async function logout() {
  const wasMicrosoft = session.value?.signedInWithMicrosoft ?? false
  signOut()
  // 本系統的登入狀態先清掉；MSAL 的快取清不掉（例如讀不到設定）只記在 console，不擋登出
  if (wasMicrosoft) await clearMicrosoftCache().catch((e: unknown) => console.warn('清除 Microsoft 登入快取失敗', e))
}
</script>

<template>
  <header class="topbar">
    <h1>AOI 不良品追蹤</h1>
    <nav v-if="session">
      <RouterLink v-if="canImportAndReview" to="/import">匯入</RouterLink>
      <RouterLink to="/results">檢測結果</RouterLink>
      <RouterLink to="/report">良率報表</RouterLink>
    </nav>
    <div v-if="session" class="who">
      <span>{{ session.displayName }}（{{ ROLE_LABELS[session.role] }}）</span>
      <button type="button" @click="logout">登出</button>
    </div>
  </header>
  <main>
    <!-- 換人登入時整個重建，不會留著上一個人查到的資料 -->
    <RouterView v-if="session" :key="session.username" />
    <LoginView v-else />
  </main>
</template>
