<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue'
import { ApiError, fetchImageUrl, getImages, reassessImage, uploadImage, type AiSuggestion, type DefectImage } from '../api'
import { AI_STATUS_LABELS, AI_VERDICT_LABELS, DEFECT_LABELS, formatPercent, formatTaipei, uploaderLabel } from '../format'

const props = defineProps<{ resultId: number; canUpload: boolean }>()
// 讓複判畫面在按鈕旁邊對照最新的建議
const emit = defineEmits<{ suggestion: [AiSuggestion | null] }>()

// AI 初判在背景做，結果只能靠重抓清單拿到：有影像在排隊或處理中時每隔一段時間重抓，
// 拿到結果、或卡太久變成可以重試時，畫面才會跟著變。模型一張約 2～3 秒，所以間隔不用太長
const PENDING_REFRESH_MS = 3_000
const HTTP_CONFLICT = 409

const images = ref<DefectImage[]>([])
const urls = ref<Record<number, string>>({})
const selectedId = ref<number | null>(null)
const busy = ref('')
const error = ref('')
// 視窗關掉（元件卸載）之後才抓回來的圖，要馬上釋放，不然 blob URL 會一直佔記憶體
let isUnmounted = false
let refreshTimer: ReturnType<typeof setTimeout> | undefined

// 跟後端算一致率的規則相同：images 依上傳時間由舊到新，取最後上傳、且有建議的那張
const latestSuggestion = computed(() => images.value.filter((i) => i.ai.status === 'Succeeded').at(-1)?.ai ?? null)
const selected = computed(() => images.value.find((i) => i.id === selectedId.value) ?? null)

const describe = (e: unknown, fallback: string) => (e instanceof ApiError ? e.message : fallback)

// 能不能重試由後端用伺服器時間算好（失敗、沒設定金鑰、或處理中卡太久）；瀏覽器的時鐘可能跟伺服器差很多
function scheduleRefreshWhilePending() {
  clearTimeout(refreshTimer)
  if (isUnmounted || !images.value.some((i) => i.ai.status === 'Queued' || i.ai.status === 'Processing')) return
  refreshTimer = setTimeout(refreshList, PENDING_REFRESH_MS)
}

async function refreshList() {
  try {
    images.value = await getImages(props.resultId)
    emit('suggestion', latestSuggestion.value)
    const missing = images.value.filter((i) => !urls.value[i.id])
    await Promise.allSettled(missing.map((i) => loadUrl(i.id)))
  } catch (e) {
    error.value = describe(e, '讀取影像失敗')
  }
  scheduleRefreshWhilePending()
}

async function loadUrl(id: number) {
  // 先等到 URL 再展開：寫成 { ...urls.value, [id]: await ... } 的話，展開發生在 await 之前，
  // 幾張圖平行載入時後完成的會蓋掉先完成的
  const url = await fetchImageUrl(id)
  if (isUnmounted) {
    URL.revokeObjectURL(url)
    return
  }
  urls.value = { ...urls.value, [id]: url }
}

function replaceImage(next: DefectImage) {
  const exists = images.value.some((i) => i.id === next.id)
  images.value = exists ? images.value.map((i) => (i.id === next.id ? next : i)) : [...images.value, next]
  emit('suggestion', latestSuggestion.value)
  scheduleRefreshWhilePending()
}

async function upload(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  input.value = ''
  if (!file) return
  busy.value = '上傳中…'
  error.value = ''
  try {
    const image = await uploadImage({ resultId: props.resultId, file })
    replaceImage(image)
    selectedId.value = image.id
    // 上傳已經成功了；只是圖抓不回來的話，訊息要分開，不然使用者會以為要重傳（重傳會被當成重複）
    await loadUrl(image.id).catch((e) => {
      error.value = describe(e, '影像已上傳，但顯示失敗，請重新開啟視窗')
    })
  } catch (e) {
    error.value = describe(e, '上傳失敗')
  } finally {
    busy.value = ''
  }
}

async function retry(image: DefectImage) {
  busy.value = '重新排隊中…'
  error.value = ''
  try {
    replaceImage(await reassessImage(image.id))
  } catch (e) {
    error.value = describe(e, '重新初判失敗')
    // 409：別人剛好在初判。重抓一次，畫面才會變成「處理中」並等結果
    if (e instanceof ApiError && e.status === HTTP_CONFLICT) await refreshList()
  } finally {
    busy.value = ''
  }
}

onMounted(async () => {
  try {
    images.value = await getImages(props.resultId)
  } catch (e) {
    error.value = describe(e, '讀取影像失敗')
    return
  }
  emit('suggestion', latestSuggestion.value)
  selectedId.value = images.value.at(-1)?.id ?? null
  // 一張抓不到（例如檔案不見了）不影響其他張
  const results = await Promise.allSettled(images.value.map((i) => loadUrl(i.id)))
  const failed = results.filter((r) => r.status === 'rejected').length
  if (failed) error.value = `有 ${failed} 張影像無法顯示`
  scheduleRefreshWhilePending()
})

onUnmounted(() => {
  isUnmounted = true
  clearTimeout(refreshTimer)
  Object.values(urls.value).forEach((url) => URL.revokeObjectURL(url))
})
</script>

<template>
  <div class="images">
    <div class="images-head">
      <span class="muted">瑕疵影像（{{ images.length }}）</span>
      <label v-if="canUpload" class="button upload">
        上傳影像
        <input type="file" accept="image/png,image/jpeg" :disabled="!!busy" @change="upload" />
      </label>
    </div>

    <figure v-if="selected" class="viewer">
      <img v-if="urls[selected.id]" :src="urls[selected.id]" :alt="`瑕疵影像 ${selected.id}`" />
      <figcaption class="muted">
        {{ uploaderLabel(selected) }}・{{ formatTaipei(selected.uploadedAtUtc) }}・{{ Math.round(selected.sizeBytes / 1024) }} KB
      </figcaption>
      <div class="ai" :class="selected.ai.status">
        <template v-if="selected.ai.status === 'Succeeded'">
          <b>AI 初判：{{ AI_VERDICT_LABELS[selected.ai.verdict!] }}</b>
          <span v-if="selected.ai.defectType">（疑似{{ DEFECT_LABELS[selected.ai.defectType] }}）</span>
          <span>・信心 {{ formatPercent(selected.ai.confidence) }}</span>
          <p>{{ selected.ai.reason }}</p>
        </template>
        <template v-else>
          <b>{{ AI_STATUS_LABELS[selected.ai.status] }}</b>
          <p v-if="selected.ai.error">{{ selected.ai.error }}</p>
        </template>
        <button v-if="canUpload && selected.ai.canReassess" type="button" :disabled="!!busy" @click="retry(selected)">重新初判</button>
      </div>
    </figure>

    <ul v-if="images.length > 1" class="thumbs">
      <li v-for="i in images" :key="i.id">
        <button
          type="button" :class="{ active: i.id === selectedId }" :aria-pressed="i.id === selectedId"
          :aria-label="`檢視影像 ${i.id}`" @click="selectedId = i.id"
        >
          <img v-if="urls[i.id]" :src="urls[i.id]" alt="" />
        </button>
      </li>
    </ul>

    <!-- 常駐、只換文字：螢幕閱讀器才會念出狀態的變化 -->
    <p class="muted" role="status">{{ busy }}</p>
    <p v-if="error" class="error" role="alert">{{ error }}</p>
  </div>
</template>
