<script setup lang="ts">
import { reactive, ref } from 'vue'
import { ApiError, login } from '../api'
import { signIn } from '../session'

const form = reactive({ username: '', password: '' })
const error = ref('')
const isSubmitting = ref(false)

async function submit() {
  if (isSubmitting.value) return
  error.value = ''
  isSubmitting.value = true
  try {
    signIn(await login(form))
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : '登入失敗，請稍後再試'
  } finally {
    isSubmitting.value = false
  }
}
</script>

<template>
  <section class="login">
    <form class="card" @submit.prevent="submit">
      <h2>登入</h2>
      <label>帳號 <input v-model="form.username" required autocomplete="username" autofocus /></label>
      <label>密碼 <input v-model="form.password" type="password" required autocomplete="current-password" /></label>
      <p v-if="error" class="error" role="alert">{{ error }}</p>
      <button type="submit" class="primary" :disabled="isSubmitting">{{ isSubmitting ? '登入中…' : '登入' }}</button>
      <p class="muted">示範帳號：viewer（只能查詢）、qa、qa2（可匯入與複判），密碼是 demo-帳號</p>
    </form>
  </section>
</template>
