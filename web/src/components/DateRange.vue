<script setup lang="ts">
// 台灣日期區間（含頭含尾），清單頁與報表頁共用
const from = defineModel<string>('from', { required: true })
const to = defineModel<string>('to', { required: true })
</script>

<template>
  <label>開始 <input v-model="from" type="date" :max="to" required /></label>
  <label>結束 <input v-model="to" type="date" :min="from" required /></label>
</template>
