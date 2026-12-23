<script setup lang="ts">
import { RouterLink, RouterView } from 'vue-router'
import { canImportAndReview, ROLE_LABELS, session, signOut } from './session'
import LoginView from './views/LoginView.vue'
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
      <button type="button" @click="signOut">登出</button>
    </div>
  </header>
  <main>
    <!-- 換人登入時整個重建，不會留著上一個人查到的資料 -->
    <RouterView v-if="session" :key="session.username" />
    <LoginView v-else />
  </main>
</template>
