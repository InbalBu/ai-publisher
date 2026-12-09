import { useEffect, useRef, useState } from 'react'
import type { DragEvent } from 'react'
import {
  Alert,
  AppBar,
  Box,
  Button,
  Chip,
  CircularProgress,
  Collapse,
  Container,
  IconButton,
  LinearProgress,
  MenuItem,
  Paper,
  Stack,
  TextField,
  Toolbar,
  ToggleButton,
  ToggleButtonGroup,
  Typography,
} from '@mui/material'
import { PublishError, checkSession, fetchCategories, logout, publishArticle } from './api'
import type { Category, PublishResult } from './api'
import { clearDraft, loadDraft, saveDraft } from './draftStore'
import LoginPage from './LoginPage'
import RichTextEditor from './RichTextEditor'
import type { RichTextEditorHandle } from './RichTextEditor'

interface ImageEntry {
  file: File
  previewUrl: string
  /** Photo credit, e.g. "צילום: ישראל ישראלי". Blank means no caption is added. */
  caption: string
}

interface VideoEntry {
  file: File
  previewUrl: string
  /** Credit, same rule as ImageEntry.caption. */
  caption: string
}

const MIN_RAW_TEXT_LENGTH = 50
/** Must match ArticlePublisher.MaxRawTextLength on the server. */
const MAX_RAW_TEXT_LENGTH = 10_000
/** Yoast's recommended minimum for an article body. Below it the form warns, but does not block. */
const MIN_WORD_COUNT = 300
/** Must match ArticleFormat.MaxVideos / VideoMaxBytes on the server. */
const MAX_VIDEOS = 3
const MAX_VIDEO_BYTES = 50 * 1000 * 1000
const VIDEO_ACCEPT = 'video/mp4,video/quicktime,video/webm'

function countWords(text: string): number {
  const trimmed = text.trim()
  return trimmed === '' ? 0 : trimmed.split(/\s+/).length
}

/** A small uppercase label with an accent bar, used to separate the form into scannable steps. */
function SectionLabel({ children }: { children: React.ReactNode }) {
  return (
    <Typography
      variant="overline"
      sx={{
        display: 'block',
        fontWeight: 700,
        color: 'primary.main',
        letterSpacing: 0.5,
        borderInlineStart: '3px solid',
        borderColor: 'primary.main',
        pl: 1.25,
        mb: 1,
      }}
    >
      {children}
    </Typography>
  )
}

function App() {
  // undefined = still checking, null = not logged in, object = logged in
  const [session, setSession] = useState<{ username: string } | null | undefined>(undefined)
  const [categories, setCategories] = useState<Category[]>([])
  const [rawText, setRawText] = useState('')
  /** Plain-text projection of rawText (markup stripped), used only for the live word/character counts - must mirror what the server actually validates against. */
  const [rawPlainText, setRawPlainText] = useState('')
  /** Content the editor is (re)created with - only consumed once per mount, see the `key` below. */
  const [initialRawText, setInitialRawText] = useState('')
  const rteRef = useRef<RichTextEditorHandle>(null)
  const [useAi, setUseAi] = useState(true)
  const [title, setTitle] = useState('')
  const [subtitle, setSubtitle] = useState('')
  const [categoryId, setCategoryId] = useState<number | ''>('')
  const [images, setImages] = useState<ImageEntry[]>([])
  const [featuredIndex, setFeaturedIndex] = useState(0)
  const [videos, setVideos] = useState<VideoEntry[]>([])
  const [dragOver, setDragOver] = useState(false)
  const [videoDragOver, setVideoDragOver] = useState(false)
  const [submitting, setSubmitting] = useState<'publish' | 'draft' | null>(null)
  const [result, setResult] = useState<PublishResult | null>(null)
  // Saving starts only after the stored draft has been read, so the empty initial
  // state can never overwrite it.
  const [draftLoaded, setDraftLoaded] = useState(false)

  useEffect(() => {
    checkSession().then(setSession).catch(() => setSession(null))
  }, [])

  useEffect(() => {
    if (session) {
      fetchCategories().then(setCategories).catch(() => setCategories([]))
    }
  }, [session])

  useEffect(() => {
    loadDraft().then((draft) => {
      if (draft) {
        // Fed into the editor's `key`-triggered remount below, rather than poked in via
        // the ref: the ref's setContent isn't guaranteed to be wired up yet this early
        // (TipTap creates the real editor instance in its own effect, one render after
        // mount), so a draft restore could silently lose the body while title/subtitle
        // (plain state) still came back fine.
        setInitialRawText(draft.rawText)
        setUseAi(draft.useAi)
        setTitle(draft.title)
        setSubtitle(draft.subtitle)
        setCategoryId(draft.categoryId)
        setImages(
          draft.images.map((image) => ({
            file: image.file,
            previewUrl: URL.createObjectURL(image.file),
            caption: image.caption,
          })),
        )
        setFeaturedIndex(draft.featuredIndex)
        // Older saved drafts predate video support and have no videos field.
        setVideos(
          (draft.videos ?? []).map((video) => ({
            file: video.file,
            previewUrl: URL.createObjectURL(video.file),
            caption: video.caption,
          })),
        )
      }
      setDraftLoaded(true)
    })
  }, [])

  useEffect(() => {
    if (!draftLoaded) return
    // Debounced so typing doesn't rewrite the stored images on every keystroke.
    const timer = window.setTimeout(() => {
      saveDraft({
        rawText,
        useAi,
        title,
        subtitle,
        categoryId,
        images: images.map(({ file, caption }) => ({ file, caption })),
        featuredIndex,
        videos: videos.map(({ file, caption }) => ({ file, caption })),
      })
    }, 400)
    return () => window.clearTimeout(timer)
  }, [draftLoaded, rawText, useAi, title, subtitle, categoryId, images, featuredIndex, videos])

  useEffect(() => {
    // Release object URLs on unmount only; per-change cleanup happens in removeImage/removeVideo.
    return () => {
      images.forEach((image) => URL.revokeObjectURL(image.previewUrl))
      videos.forEach((video) => URL.revokeObjectURL(video.previewUrl))
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  function addImages(fileList: FileList | null) {
    if (!fileList) return
    const added = Array.from(fileList)
      .filter((file) => file.type.startsWith('image/'))
      .map((file) => ({
        file,
        previewUrl: URL.createObjectURL(file),
        caption: '',
      }))
    setImages((prev) => [...prev, ...added])
  }

  function handleDrop(e: DragEvent<HTMLLabelElement>) {
    e.preventDefault()
    setDragOver(false)
    addImages(e.dataTransfer.files)
  }

  function updateCaption(index: number, caption: string) {
    setImages((prev) => prev.map((image, i) => (i === index ? { ...image, caption } : image)))
  }

  function removeImage(index: number) {
    setImages((prev) => {
      URL.revokeObjectURL(prev[index].previewUrl)
      return prev.filter((_, i) => i !== index)
    })
    setFeaturedIndex((prev) => {
      if (index === prev) return 0
      return index < prev ? prev - 1 : prev
    })
  }

  function addVideos(fileList: FileList | null) {
    if (!fileList) return
    setVideos((prev) => {
      const room = Math.max(0, MAX_VIDEOS - prev.length)
      const added = Array.from(fileList)
        .filter((file) => file.type.startsWith('video/') && file.size <= MAX_VIDEO_BYTES)
        .slice(0, room)
        .map((file) => ({
          file,
          previewUrl: URL.createObjectURL(file),
          caption: '',
        }))
      return [...prev, ...added]
    })
  }

  function handleVideoDrop(e: DragEvent<HTMLLabelElement>) {
    e.preventDefault()
    setVideoDragOver(false)
    addVideos(e.dataTransfer.files)
  }

  function updateVideoCaption(index: number, caption: string) {
    setVideos((prev) => prev.map((video, i) => (i === index ? { ...video, caption } : video)))
  }

  function removeVideo(index: number) {
    setVideos((prev) => {
      URL.revokeObjectURL(prev[index].previewUrl)
      return prev.filter((_, i) => i !== index)
    })
  }

  const wordCount = countWords(rawPlainText)

  const canSubmit =
    rawPlainText.trim().length >= MIN_RAW_TEXT_LENGTH &&
    rawPlainText.length <= MAX_RAW_TEXT_LENGTH &&
    categoryId !== '' &&
    images.length > 0 &&
    submitting === null &&
    (useAi || (title.trim().length > 0 && subtitle.trim().length > 0))

  function resetForm() {
    images.forEach((image) => URL.revokeObjectURL(image.previewUrl))
    videos.forEach((video) => URL.revokeObjectURL(video.previewUrl))
    rteRef.current?.setContent('')
    setUseAi(true)
    setTitle('')
    setSubtitle('')
    setCategoryId('')
    setImages([])
    setFeaturedIndex(0)
    setVideos([])
  }

  async function handleSubmit(status: 'publish' | 'draft') {
    if (!canSubmit) return

    setSubmitting(status)
    setResult(null)
    try {
      const outcome = await publishArticle({
        rawText,
        categoryId,
        status,
        featuredImageIndex: featuredIndex,
        images: images.map((i) => i.file),
        captions: images.map((i) => i.caption),
        videos: videos.map((v) => v.file),
        videoCaptions: videos.map((v) => v.caption),
        useAi,
        title,
        subtitle,
      })
      // The article now exists on WordPress, so the saved draft has done its job.
      // A failed submit keeps everything so the operator can retry.
      if (outcome.success) {
        resetForm()
        clearDraft()
      }
      setResult(outcome)
    } catch (err) {
      setResult({
        success: false,
        elapsedMs: 0,
        error: err instanceof Error ? err.message : 'שגיאה לא ידועה',
        code: err instanceof PublishError ? err.code : 'UNKNOWN',
      })
    } finally {
      setSubmitting(null)
    }
  }

  if (session === undefined) {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', pt: 12 }}>
        <CircularProgress />
      </Box>
    )
  }

  if (session === null) {
    return <LoginPage onSuccess={() => checkSession().then(setSession)} />
  }

  async function handleLogout() {
    await logout()
    setSession(null)
  }

  return (
    <Box sx={{ minHeight: '100dvh', bgcolor: 'background.default', pb: { xs: 10, sm: 4 } }}>
      <AppBar
        position="sticky"
        elevation={0}
        sx={{
          background: 'linear-gradient(135deg, #1a56db 0%, #1741a6 100%)',
        }}
      >
        <Toolbar sx={{ gap: 1, flexWrap: 'wrap', py: 1 }}>
          <Typography variant="h6" component="h1" sx={{ fontWeight: 700, flexGrow: 1 }}>
            פרסום כתבה
          </Typography>
          <Chip
            size="small"
            label={session.username}
            sx={{ bgcolor: 'rgba(255,255,255,0.15)', color: 'common.white', fontWeight: 600 }}
          />
          <Button size="small" onClick={handleLogout} sx={{ color: 'common.white' }}>
            התנתקות
          </Button>
        </Toolbar>
      </AppBar>

      <Container maxWidth="md" sx={{ pt: { xs: 2, sm: 3 } }}>
        <Typography variant="body2" color="text.secondary" sx={{ mb: 2 }}>
          הדביקו טקסט גולמי, בחרו קטגוריה, העלו תמונות וסמנו תמונה ראשית.
        </Typography>

        <Paper
          elevation={0}
          sx={{
            p: { xs: 2, sm: 3 },
            border: '1px solid',
            borderColor: 'divider',
            boxShadow: '0 8px 24px rgba(20, 40, 90, 0.06)',
          }}
        >
          <Stack spacing={3.5}>
            <Box>
              <SectionLabel>טקסט הכתבה</SectionLabel>
              <RichTextEditor
                // Remounts once the draft (if any) has loaded, so the editor is created
                // with the restored content directly instead of racing a ref call.
                key={draftLoaded ? 'loaded' : 'loading'}
                ref={rteRef}
                initialContent={initialRawText}
                placeholder="הדביקו כאן את הטקסט הגולמי של הכתבה..."
                maxLength={MAX_RAW_TEXT_LENGTH}
                onChange={(html, plainText) => {
                  setRawText(html)
                  setRawPlainText(plainText)
                }}
              />
              <Stack direction="row" sx={{ mt: 0.5, justifyContent: 'space-between' }}>
                <Typography variant="caption" color="text.secondary">
                  {rawPlainText.trim().length < MIN_RAW_TEXT_LENGTH
                    ? `לפחות ${MIN_RAW_TEXT_LENGTH} תווים`
                    : rawPlainText.length >= MAX_RAW_TEXT_LENGTH
                      ? 'הגעתם למגבלת התווים, הטקסט לא יכול להיות ארוך מזה'
                      : ''}
                </Typography>
                <Typography
                  variant="caption"
                  color={rawPlainText.length >= MAX_RAW_TEXT_LENGTH ? 'error.main' : 'text.secondary'}
                >
                  {rawPlainText.length} / {MAX_RAW_TEXT_LENGTH} תווים
                </Typography>
              </Stack>
              <Typography
                variant="caption"
                color={wordCount < MIN_WORD_COUNT ? 'warning.main' : 'text.secondary'}
                sx={{ display: 'block', mt: 0.5 }}
              >
                {wordCount} מילים
                {wordCount > 0 &&
                  wordCount < MIN_WORD_COUNT &&
                  ` - מתחת ל-${MIN_WORD_COUNT} מילים. הכתבה עלולה לקבל ציון SEO נמוך, מומלץ להוסיף תוכן.`}
              </Typography>
            </Box>

            <Box>
              <SectionLabel>עיבוד הכתבה</SectionLabel>
              <ToggleButtonGroup
                value={useAi ? 'ai' : 'manual'}
                exclusive
                fullWidth
                onChange={(_, value) => {
                  if (value) setUseAi(value === 'ai')
                }}
              >
                <ToggleButton value="ai" sx={{ py: 1.25 }}>
                  ✨ עם AI
                </ToggleButton>
                <ToggleButton value="manual" sx={{ py: 1.25 }}>
                  ✍️ בלי AI
                </ToggleButton>
              </ToggleButtonGroup>
              <Typography variant="caption" color="text.secondary" sx={{ display: 'block', mt: 0.5 }}>
                {useAi
                  ? 'ה-AI ינסח מחדש, ייצור כותרת ויחלק לפסקאות אוטומטית.'
                  : 'הטקסט יפורסם כפי שהוא, מחולק לפסקאות. הכותרות שלכם.'}
              </Typography>
            </Box>

            <Collapse in={!useAi} unmountOnExit>
              <Stack spacing={2}>
                <TextField
                  label="כותרת ראשית"
                  value={title}
                  onChange={(e) => setTitle(e.target.value)}
                  fullWidth
                />
                <TextField
                  label="כותרת משנה"
                  multiline
                  minRows={2}
                  value={subtitle}
                  onChange={(e) => setSubtitle(e.target.value)}
                  fullWidth
                />
              </Stack>
            </Collapse>

            <Box>
              <SectionLabel>קטגוריה</SectionLabel>
              <TextField
                select
                value={categoryId}
                onChange={(e) => setCategoryId(Number(e.target.value))}
                fullWidth
                slotProps={{ select: { displayEmpty: true } }}
              >
                <MenuItem value="" disabled>
                  <Typography component="span" color="text.secondary">
                    בחרו קטגוריה
                  </Typography>
                </MenuItem>
                {categories.map((c) => (
                  <MenuItem key={c.id} value={c.id}>
                    {c.name}
                  </MenuItem>
                ))}
              </TextField>
            </Box>

            <Box>
              <SectionLabel>תמונות</SectionLabel>

              <Box
                component="label"
                onDragOver={(e) => {
                  e.preventDefault()
                  setDragOver(true)
                }}
                onDragLeave={() => setDragOver(false)}
                onDrop={handleDrop}
                sx={{
                  display: 'flex',
                  flexDirection: 'column',
                  alignItems: 'center',
                  justifyContent: 'center',
                  gap: 0.5,
                  textAlign: 'center',
                  cursor: 'pointer',
                  borderRadius: 3,
                  border: '2px dashed',
                  borderColor: dragOver ? 'primary.main' : 'divider',
                  bgcolor: dragOver ? 'action.hover' : 'transparent',
                  py: 3,
                  px: 2,
                  transition: 'all 0.15s ease',
                }}
              >
                <Typography variant="h5" component="span">
                  📷
                </Typography>
                <Typography variant="body2" sx={{ fontWeight: 600 }}>
                  לחצו להעלאת תמונות או גררו אותן לכאן
                </Typography>
                <Typography variant="caption" color="text.secondary">
                  ניתן לבחור כמה תמונות יחד
                </Typography>
                <input
                  type="file"
                  accept="image/*"
                  multiple
                  hidden
                  onChange={(e) => addImages(e.target.files)}
                />
              </Box>

              {images.length > 0 && (
                <Box
                  sx={{
                    mt: 2,
                    display: 'grid',
                    gridTemplateColumns: 'repeat(auto-fill, minmax(150px, 1fr))',
                    gap: 1.5,
                  }}
                >
                  {images.map((image, index) => {
                    const isFeatured = featuredIndex === index
                    return (
                      <Paper
                        key={image.previewUrl}
                        variant="outlined"
                        sx={{
                          overflow: 'hidden',
                          borderRadius: 2.5,
                          borderColor: isFeatured ? 'primary.main' : 'divider',
                          borderWidth: isFeatured ? 2 : 1,
                        }}
                      >
                        <Box sx={{ position: 'relative' }}>
                          <Box
                            component="img"
                            src={image.previewUrl}
                            alt=""
                            onClick={() => setFeaturedIndex(index)}
                            sx={{
                              width: '100%',
                              height: 110,
                              objectFit: 'cover',
                              display: 'block',
                              cursor: 'pointer',
                            }}
                          />
                          <Chip
                            size="small"
                            label="ראשית"
                            onClick={() => setFeaturedIndex(index)}
                            color={isFeatured ? 'primary' : 'default'}
                            sx={{
                              position: 'absolute',
                              insetInlineStart: 6,
                              bottom: 6,
                              fontWeight: 600,
                              cursor: 'pointer',
                              opacity: isFeatured ? 1 : 0.85,
                            }}
                          />
                          <IconButton
                            size="small"
                            onClick={() => removeImage(index)}
                            aria-label="הסרת תמונה"
                            sx={{
                              position: 'absolute',
                              insetInlineEnd: 4,
                              top: 4,
                              bgcolor: 'rgba(0,0,0,0.55)',
                              color: 'common.white',
                              '&:hover': { bgcolor: 'rgba(0,0,0,0.75)' },
                              width: 26,
                              height: 26,
                            }}
                          >
                            ✕
                          </IconButton>
                        </Box>
                        <TextField
                          size="small"
                          fullWidth
                          placeholder="קרדיט לתמונה (אופציונלי)"
                          value={image.caption}
                          onChange={(e) => updateCaption(index, e.target.value)}
                          variant="standard"
                          sx={{ px: 1, py: 0.5 }}
                        />
                      </Paper>
                    )
                  })}
                </Box>
              )}
            </Box>

            <Box>
              <SectionLabel>סרטונים (אופציונלי)</SectionLabel>

              <Box
                component="label"
                onDragOver={(e) => {
                  e.preventDefault()
                  setVideoDragOver(true)
                }}
                onDragLeave={() => setVideoDragOver(false)}
                onDrop={handleVideoDrop}
                sx={{
                  display: 'flex',
                  flexDirection: 'column',
                  alignItems: 'center',
                  justifyContent: 'center',
                  gap: 0.5,
                  textAlign: 'center',
                  cursor: videos.length >= MAX_VIDEOS ? 'default' : 'pointer',
                  borderRadius: 3,
                  border: '2px dashed',
                  borderColor: videoDragOver ? 'primary.main' : 'divider',
                  bgcolor: videoDragOver ? 'action.hover' : 'transparent',
                  py: 3,
                  px: 2,
                  opacity: videos.length >= MAX_VIDEOS ? 0.5 : 1,
                  transition: 'all 0.15s ease',
                }}
              >
                <Typography variant="h5" component="span">
                  🎬
                </Typography>
                <Typography variant="body2" sx={{ fontWeight: 600 }}>
                  לחצו להעלאת סרטונים או גררו אותם לכאן
                </Typography>
                <Typography variant="caption" color="text.secondary">
                  עד {MAX_VIDEOS} סרטונים, {MAX_VIDEO_BYTES / 1_000_000} מגה כל אחד (MP4 / MOV / WebM)
                </Typography>
                <input
                  type="file"
                  accept={VIDEO_ACCEPT}
                  multiple
                  hidden
                  disabled={videos.length >= MAX_VIDEOS}
                  onChange={(e) => addVideos(e.target.files)}
                />
              </Box>

              {videos.length > 0 && (
                <Stack spacing={1.5} sx={{ mt: 2 }}>
                  {videos.map((video, index) => (
                    <Paper
                      key={video.previewUrl}
                      variant="outlined"
                      sx={{ overflow: 'hidden', borderRadius: 2.5 }}
                    >
                      <Box sx={{ position: 'relative' }}>
                        <Box
                          component="video"
                          src={video.previewUrl}
                          controls
                          sx={{ width: '100%', maxHeight: 220, display: 'block', bgcolor: 'common.black' }}
                        />
                        <IconButton
                          size="small"
                          onClick={() => removeVideo(index)}
                          aria-label="הסרת סרטון"
                          sx={{
                            position: 'absolute',
                            insetInlineEnd: 4,
                            top: 4,
                            bgcolor: 'rgba(0,0,0,0.55)',
                            color: 'common.white',
                            '&:hover': { bgcolor: 'rgba(0,0,0,0.75)' },
                            width: 26,
                            height: 26,
                          }}
                        >
                          ✕
                        </IconButton>
                      </Box>
                      <TextField
                        size="small"
                        fullWidth
                        placeholder="קרדיט לסרטון (אופציונלי)"
                        value={video.caption}
                        onChange={(e) => updateVideoCaption(index, e.target.value)}
                        variant="standard"
                        sx={{ px: 1, py: 0.5 }}
                      />
                    </Paper>
                  ))}
                </Stack>
              )}
            </Box>
          </Stack>
        </Paper>

        {result && (
          <Alert severity={result.success ? 'success' : 'error'} sx={{ mt: 3, borderRadius: 2.5 }}>
            {result.success ? (
              <>
                פורסם בהצלחה: <strong>{result.title}</strong> ({(result.elapsedMs / 1000).toFixed(1)} שניות)
                {result.url && (
                  <>
                    {' - '}
                    <a href={result.url} target="_blank" rel="noreferrer">
                      צפייה בכתבה
                    </a>
                  </>
                )}
              </>
            ) : (
              <>
                <strong>הפרסום נכשל.</strong> {result.error}
                <Box component="span" sx={{ display: 'block', mt: 0.5 }}>
                  הכתבה לא פורסמה והטופס נשמר, אפשר לנסות שוב.
                </Box>
                {result.code && (
                  <Box component="span" sx={{ display: 'block', mt: 0.5, opacity: 0.7, fontSize: '0.8rem' }}>
                    קוד שגיאה: {result.code}
                  </Box>
                )}
              </>
            )}
          </Alert>
        )}

        {/* Desktop/tablet actions live inline; the sticky bar below takes over on mobile. */}
        <Stack
          direction="row"
          spacing={2}
          sx={{ mt: 3, display: { xs: 'none', sm: 'flex' } }}
        >
          <Button
            variant="outlined"
            size="large"
            disabled={!canSubmit}
            onClick={() => handleSubmit('draft')}
          >
            {submitting === 'draft' ? 'שומר טיוטה...' : 'שמירת טיוטה'}
          </Button>
          <Button
            variant="contained"
            size="large"
            disabled={!canSubmit}
            onClick={() => handleSubmit('publish')}
          >
            {submitting === 'publish' ? 'מפרסם...' : 'פרסום'}
          </Button>
        </Stack>
      </Container>

      {/* Mobile: actions pinned to the bottom of the viewport so they're always one thumb-reach away, no scrolling to find them. */}
      <Box
        sx={{
          display: { xs: 'flex', sm: 'none' },
          position: 'fixed',
          insetInline: 0,
          bottom: 0,
          gap: 1.5,
          p: 1.5,
          pb: 'calc(12px + env(safe-area-inset-bottom))',
          bgcolor: 'background.paper',
          borderTop: '1px solid',
          borderColor: 'divider',
          boxShadow: '0 -6px 20px rgba(20, 40, 90, 0.08)',
          zIndex: (t) => t.zIndex.appBar,
        }}
      >
        <Button
          variant="outlined"
          fullWidth
          size="large"
          disabled={!canSubmit}
          onClick={() => handleSubmit('draft')}
        >
          {submitting === 'draft' ? 'שומר...' : 'טיוטה'}
        </Button>
        <Button
          variant="contained"
          fullWidth
          size="large"
          disabled={!canSubmit}
          onClick={() => handleSubmit('publish')}
        >
          {submitting === 'publish' ? 'מפרסם...' : 'פרסום'}
        </Button>
      </Box>

      {submitting && (
        <LinearProgress
          sx={{ position: 'fixed', insetInline: 0, top: 0, zIndex: (t) => t.zIndex.tooltip }}
        />
      )}
    </Box>
  )
}

export default App
