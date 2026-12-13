<script setup lang="ts">
import { RouterLink, RouterView } from 'vue-router'
</script>

<template>
  <header class="topbar">
    <h1>AOI 不良品追蹤</h1>
    <nav>
      <RouterLink to="/import">匯入</RouterLink>
      <RouterLink to="/results">檢測結果</RouterLink>
      <RouterLink to="/report">良率報表</RouterLink>
    </nav>
  </header>
  <main>
    <RouterView />
  </main>
</template>
