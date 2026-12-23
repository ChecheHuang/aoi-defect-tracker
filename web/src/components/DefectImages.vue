<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue'
import { ApiError, fetchImageUrl, getImages, reassessImage, uploadImage, type AiSuggestion, type DefectImage } from '../api'
import { AI_STATUS_LABELS, AI_VERDICT_LABELS, DEFECT_LABELS, formatPercent, formatTaipei } from '../format'

const props = defineProps<{ resultId: number; canUpload: boolean }>()
// 讓複判畫面在按鈕旁邊對照最新的建議
const emit = defineEmits<{ suggestion: [AiSuggestion | null] }>()

const images = ref<DefectImage[]>([])
const urls = ref<Record<number, string>>({})
const selectedId = ref<number | null>(null)
const busy = ref('')
const error = ref('')

// 跟後端一致：取最後一張有建議的影像
const latestSuggestion = computed(() => images.value.filter((i) => i.ai.status === 'Succeeded').at(-1)?.ai ?? null)
const selected = computed(() => images.value.find((i) => i.id === selectedId.value) ?? null)

const describe = (e: unknown, fallback: string) => (e instanceof ApiError ? e.message : fallback)

async function loadUrl(id: number) {
  // 先等到 URL 再展開：寫成 { ...urls.value, [id]: await ... } 的話，展開發生在 await 之前，
  // 幾張圖平行載入時後完成的會蓋掉先完成的
  const url = await fetchImageUrl(id)
  urls.value = { ...urls.value, [id]: url }
}

function replaceImage(next: DefectImage) {
  const exists = images.value.some((i) => i.id === next.id)
  images.value = exists ? images.value.map((i) => (i.id === next.id ? next : i)) : [...images.value, next]
  emit('suggestion', latestSuggestion.value)
}

async function upload(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  input.value = ''
  if (!file) return
  busy.value = '上傳中，等視覺模型初判…'
  error.value = ''
  try {
    const image = await uploadImage({ resultId: props.resultId, file })
    replaceImage(image)
    selectedId.value = image.id
    await loadUrl(image.id)
  } catch (e) {
    error.value = describe(e, '上傳失敗')
  } finally {
    busy.value = ''
  }
}

async function retry(image: DefectImage) {
  busy.value = '重新初判中…'
  error.value = ''
  try {
    replaceImage(await reassessImage(image.id))
  } catch (e) {
    error.value = describe(e, '重新初判失敗')
  } finally {
    busy.value = ''
  }
}

onMounted(async () => {
  try {
    images.value = await getImages(props.resultId)
    emit('suggestion', latestSuggestion.value)
    selectedId.value = images.value.at(-1)?.id ?? null
    await Promise.all(images.value.map((i) => loadUrl(i.id)))
  } catch (e) {
    error.value = describe(e, '讀取影像失敗')
  }
})

// blob URL 不釋放會一直佔記憶體
onUnmounted(() => Object.values(urls.value).forEach((url) => URL.revokeObjectURL(url)))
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
        {{ selected.uploadedByName ?? selected.uploadedBy }}・{{ formatTaipei(selected.uploadedAtUtc) }}・{{ Math.round(selected.sizeBytes / 1024) }} KB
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
        <button v-if="canUpload && selected.ai.status !== 'Succeeded'" type="button" :disabled="!!busy" @click="retry(selected)">重新初判</button>
      </div>
    </figure>

    <ul v-if="images.length > 1" class="thumbs">
      <li v-for="i in images" :key="i.id">
        <button type="button" :class="{ active: i.id === selectedId }" :aria-label="`檢視影像 ${i.id}`" @click="selectedId = i.id">
          <img v-if="urls[i.id]" :src="urls[i.id]" alt="" />
        </button>
      </li>
    </ul>

    <p v-if="busy" class="muted" role="status">{{ busy }}</p>
    <p v-if="error" class="error" role="alert">{{ error }}</p>
  </div>
</template>
