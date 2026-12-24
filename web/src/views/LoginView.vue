<script setup lang="ts">
import { onMounted, reactive, ref } from 'vue'
import { ApiError, getAuthConfig, login, loginWithEntra } from '../api'
import { prepareMicrosoftSignIn, type MicrosoftSignIn } from '../microsoft'
import { signIn } from '../session'

const form = reactive({ username: '', password: '' })
const error = ref('')
const isSubmitting = ref(false)
// 後端有設定 Entra 才會有值；沒有的話整個 Microsoft 登入區塊不顯示
const microsoftSignIn = ref<MicrosoftSignIn | null>(null)
// 讀不到設定（API 5xx、連不上）或 MSAL 載入失敗時要說出來，不默默把按鈕藏起來，讓人以為公司沒開 Microsoft 登入
const microsoftUnavailable = ref('')

onMounted(async () => {
  try {
    const { entra } = await getAuthConfig()
    if (entra.enabled) microsoftSignIn.value = await prepareMicrosoftSignIn(entra)
  } catch (e) {
    console.error('Microsoft 登入初始化失敗', e)
    microsoftUnavailable.value = 'Microsoft 帳號登入暫時無法使用，請稍後重新整理，或先用示範帳號登入'
  }
})

async function attempt(action: () => Promise<void>) {
  if (isSubmitting.value) return
  error.value = ''
  isSubmitting.value = true
  try {
    await action()
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : '登入失敗，請稍後再試'
  } finally {
    isSubmitting.value = false
  }
}

const submit = () => attempt(async () => signIn(await login(form)))

const submitMicrosoft = (start: MicrosoftSignIn) => attempt(async () => {
  const idToken = await start()
  if (idToken) signIn({ ...(await loginWithEntra(idToken)), signedInWithMicrosoft: true })
})
</script>

<template>
  <section class="login">
    <form class="card" @submit.prevent="submit">
      <h2>登入</h2>
      <template v-if="microsoftSignIn">
        <button type="button" class="primary" :disabled="isSubmitting" @click="submitMicrosoft(microsoftSignIn)">使用 Microsoft 帳號登入</button>
        <p class="muted">或使用示範帳號</p>
      </template>
      <p v-else-if="microsoftUnavailable" class="error" role="alert">{{ microsoftUnavailable }}</p>
      <label>帳號 <input v-model="form.username" required autocomplete="username" autofocus /></label>
      <label>密碼 <input v-model="form.password" type="password" required autocomplete="current-password" /></label>
      <p v-if="error" class="error" role="alert">{{ error }}</p>
      <button type="submit" :class="{ primary: !microsoftSignIn }" :disabled="isSubmitting">{{ isSubmitting ? '登入中…' : '登入' }}</button>
      <p class="muted">示範帳號：viewer（只能查詢）、qa、qa2（可匯入與複判），密碼是 demo-帳號</p>
    </form>
  </section>
</template>
