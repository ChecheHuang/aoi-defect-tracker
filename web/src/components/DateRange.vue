<script setup lang="ts">
const from = defineModel<string>('from', { required: true })
const to = defineModel<string>('to', { required: true })
</script>

<template>
  <label>開始 <input v-model="from" type="date" :max="to" required /></label>
  <label>結束 <input v-model="to" type="date" :min="from" required /></label>
</template>
